"""ING Antminer discount hunter -> Telegram.

Searches eBay for Antminer listings, prices each against CLEANED sold comps
(real units of the exact model, accessories/for-parts/lots removed), and sends a
Telegram "DISCOUNT" alert with the link when a listing is >= DISCOUNT_PCT below the
sold-comp median with at least MIN_COMPS clean comps behind it.

    python hunter.py --dry-run        # find + print, send nothing
    python hunter.py --probe "s19j pro"   # just show the cleaned comp median for a model
    python hunter.py                   # live: send Telegram alerts (deduped)

Why the filtering matters: comps.php keyword search returns mostly accessories
(fans, control boards) and a loose match across the whole table, so a naive median
is meaningless. Everything below is about trusting the number.
"""
import argparse, base64, ctypes, ctypes.wintypes as wt, json, os, re, statistics, time, urllib.parse, urllib.request, urllib.error
from datetime import datetime, timezone, timedelta

CRED   = os.path.expandvars(r"%LOCALAPPDATA%\ING AutoLister\credentials.json")
TGFILE = os.path.expandvars(r"%LOCALAPPDATA%\ING AutoLister\antminer-watch\telegram.dpapi")
STATE  = os.path.expandvars(r"%LOCALAPPDATA%\ING AutoLister\antminer-watch\discount-hunter-seen.json")
COMPS  = "https://inglisting.com/comps-api/comps.php"
COMPS_KEY = "7a3257be07ac32df5e3f4e28e8bac08810ca30afdc259a98"

DISCOUNT_PCT = 15        # alert when net price is this % or more below the comp median
MIN_COMPS    = 3         # require at least this many CLEAN same-model sold comps
COMP_DAYS    = 120       # only count sold comps from the last N days (fresher = less false "discount")
PRICE_FLOOR  = 40        # below this = accessory/auction-artifact; the regex is the real guard
MAX_PER_RUN  = 12        # cap alerts per run so a market-wide dip can't flood Telegram

# Every model the hunter recognizes, MOST SPECIFIC FIRST so "s19j pro+" beats "s19j pro"
# beats "s19", and "ks5 pro" beats "ks5". Bitmain/Antminer lineup, SHA-256 + altcoin.
MODELS = [
    # SHA-256 (Bitcoin)
    "s21 xp hyd","s21 xp imm","s21 xp","s21 pro","s21+ hyd","s21 hyd","s21+","s21",
    "s19 xp hyd","s19 xp","s19k pro","s19j pro+","s19j pro","s19 pro+ hyd","s19 pro hyd",
    "s19a pro","s19a","s19 pro","s19j","s19 xp","s19",
    "s17+ pro","s17e","s17 pro","s17+","s17",
    "s9k","s9 se","s9j","s9",
    "t21","t19","t17+","t17",
    # Scrypt (Litecoin/Dogecoin)
    "l9","l7","l3++","l3+",
    # Kaspa (kHeavyHash)
    "ks5 pro","ks5","ks3","k7",
    # Zcash (Equihash)
    "z15 pro","z15",
    # Ethash-class / ETC
    "e9 pro","e9",
    # Dash (X11)
    "d9","d7","d3",
    # Handshake / Decred / Blake
    "hs3","dr7","dr5",
]
ACCESSORY = re.compile(r"\b(fan|cooling|cooler|psu|power supply|apw\d|pdu|control(?:ler)? board|board only|"
    r"hash\s?board|chip|bm13|cable|cord|wire|bracket|frame|chassis|box|litesound|sound|silenc|heat\s?sink|"
    r"radiator|screen|lcd|display|pcb|adapter|riser|shroud|duct|tube|standoff|screw|sticker|decal|manual|"
    r"mount|rack|shelf|test\s?fixture|fixture|jig|dummy|sample)\b", re.I)
FOR_X   = re.compile(r"\b(for|fits|compatible|replacement)\b.{0,20}\bantminer\b|\bantminer\b.{0,20}\b(fan|board|psu)\b", re.I)
PARTS   = re.compile(r"\b(for parts|not working|parts only|repair|as-?is|broken|faulty|dead)\b", re.I)
LOT     = re.compile(r"\b(?:lot of|qty|quantity|set of)\s*(\d{1,3})\b|\b(\d{1,3})\s*x\b|\((\d{1,3})\s*(?:units?|pcs?)\)", re.I)

# ---------- helpers ----------
def creds():
    return json.load(open(CRED, encoding="utf-8-sig"))

def ebay_token(c):
    basic = base64.b64encode(f"{c['EbayClientId']}:{c['EbayClientSecret']}".encode()).decode()
    body = urllib.parse.urlencode({"grant_type":"client_credentials","scope":"https://api.ebay.com/oauth/api_scope"}).encode()
    r = urllib.request.Request("https://api.ebay.com/identity/v1/oauth2/token", data=body,
        headers={"Authorization":"Basic "+basic,"Content-Type":"application/x-www-form-urlencoded"})
    return json.load(urllib.request.urlopen(r, timeout=30))["access_token"]

def ebay_search(tok, q, limit=50):
    url = "https://api.ebay.com/buy/browse/v1/item_summary/search?" + urllib.parse.urlencode(
        {"q":q,"limit":str(limit),"filter":"buyingOptions:{FIXED_PRICE}","sort":"price"})
    r = urllib.request.Request(url, headers={"Authorization":"Bearer "+tok,"X-EBAY-C-MARKETPLACE-ID":"EBAY_US"})
    try:
        with urllib.request.urlopen(r, timeout=45) as resp: return json.load(resp).get("itemSummaries") or []
    except urllib.error.HTTPError as e: print("ebay err", q, e.code); return []

def comps_rows(q, limit=500):
    url = f"{COMPS}?key={COMPS_KEY}&q={urllib.parse.quote(q)}&limit={limit}&mode=rows"
    r = urllib.request.Request(url, headers={"User-Agent":"ING-DiscountHunter/1.0"})
    try:
        with urllib.request.urlopen(r, timeout=45) as resp:
            j = json.load(resp); return j if isinstance(j,list) else (j.get("results") or j.get("rows") or j.get("data") or [])
    except Exception as e: print("comps err", q, e); return []

def model_of(title):
    t = " " + re.sub(r"[^a-z0-9+ ]", " ", title.lower()) + " "
    t = re.sub(r"\s+", " ", t)
    for m in MODELS:
        if (" " + m + " ") in t or (" bitmain " + m) in t or t.strip().startswith(m + " ") or (" " + m) in t:
            return m
    return None

def lot_qty(title):
    m = LOT.search(title)
    if not m: return 1
    for g in m.groups():
        if g and g.isdigit():
            n = int(g)
            if 1 <= n <= 200: return n
    return 1

def is_real_unit(title, model):
    if model is None: return False
    if ACCESSORY.search(title) or FOR_X.search(title): return False
    return True

def clean_comp_median(model, verbose=False):
    """Median per-unit sold price of REAL same-model working units, last COMP_DAYS."""
    rows = comps_rows("antminer " + model)
    cutoff = datetime.now(timezone.utc) - timedelta(days=COMP_DAYS)
    prices = []
    kept = []
    for r in rows:
        title = r.get("Title","")
        if model_of(title) != model: continue           # exact model only
        if not is_real_unit(title, model): continue      # no accessories/"for antminer"
        if PARTS.search(title): continue                 # comps = working units
        try:
            price = float(r.get("Price") or 0) + float(r.get("Shipping") or 0)
        except (TypeError, ValueError): continue
        q = lot_qty(title)
        per = price / q
        if per < PRICE_FLOOR: continue                   # junk/accessory price
        sd = r.get("SoldDate") or r.get("DateCollected")
        if sd:
            try:
                d = datetime.fromisoformat(str(sd).replace("Z","+00:00"))
                if d.tzinfo is None: d = d.replace(tzinfo=timezone.utc)
                if d < cutoff: continue
            except ValueError: pass
        prices.append(round(per,2)); kept.append((round(per,2), q, title[:70]))
    if verbose:
        print(f"  model '{model}': {len(rows)} raw rows -> {len(prices)} clean comps")
        for p,q,ti in sorted(kept)[:12]: print(f"     ${p:>8,.2f}  x{q}  {ti}")
    if len(prices) < MIN_COMPS: return None, len(prices)
    return statistics.median(prices), len(prices)

# ---------- telegram ----------
class _B(ctypes.Structure): _fields_=[("cb",wt.DWORD),("pb",ctypes.POINTER(ctypes.c_char))]
def _dpapi(d):
    i=_B(len(d),ctypes.cast(ctypes.create_string_buffer(d,len(d)),ctypes.POINTER(ctypes.c_char))); o=_B()
    if not ctypes.windll.crypt32.CryptUnprotectData(ctypes.byref(i),None,None,None,None,0,ctypes.byref(o)): raise OSError("dpapi")
    try: return ctypes.string_at(o.pb,o.cb)
    finally: ctypes.windll.kernel32.LocalFree(o.pb)
def tg_send(text):
    cfg = json.loads(_dpapi(open(TGFILE,"rb").read()))
    data = json.dumps({"chat_id":cfg["chat_id"],"text":text,"parse_mode":"HTML","disable_web_page_preview":False}).encode()
    r = urllib.request.Request(f"https://api.telegram.org/bot{cfg['token']}/sendMessage", data=data,
        headers={"Content-Type":"application/json"})
    with urllib.request.urlopen(r, timeout=20) as resp: return json.load(resp).get("ok")

def load_seen():
    try: return set(json.load(open(STATE, encoding="utf-8")))
    except Exception: return set()
def save_seen(s):
    os.makedirs(os.path.dirname(STATE), exist_ok=True)
    json.dump(sorted(s), open(STATE,"w",encoding="utf-8"))

# ---------- main ----------
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--probe", metavar="MODEL")
    ap.add_argument("--max", type=int, default=MAX_PER_RUN, help="max alerts to send this run")
    a = ap.parse_args()
    if a.probe:
        med, n = clean_comp_median(a.probe.lower(), verbose=True)
        print(f"\n=> {a.probe}: clean comp median = {('$%.2f (n=%d)'%(med,n)) if med else 'INSUFFICIENT (%d clean comps)'%n}")
        return
    c = creds(); tok = ebay_token(c)
    seen = load_seen(); comp_cache = {}
    # Family-level searches catch the listings; model_of() classifies each to the exact variant.
    queries = ["antminer s21","antminer s19","antminer s17","antminer s9","antminer t21","antminer t19",
               "antminer t17","antminer l9","antminer l7","antminer l3","antminer ks5","antminer ks3",
               "antminer k7","antminer z15","antminer e9","antminer d9","antminer d7","antminer hs3"]
    found = 0; sent = 0
    for q in queries:
        if not a.dry_run and sent >= a.max: break
        for it in ebay_search(tok, q, 100):
            iid = it.get("itemId","")
            title = it.get("title","")
            model = model_of(title)
            if not is_real_unit(title, model): continue
            cond_raw = (it.get("condition") or "")
            # A broken unit is cheap for a reason; comparing it to working comps = false "discount".
            if PARTS.search(title) or "part" in cond_raw.lower() or "not working" in cond_raw.lower(): continue
            try:
                price = float((it.get("price") or {}).get("value") or 0)
            except (TypeError, ValueError): continue
            so = it.get("shippingOptions") or []
            ship = 0.0
            if so:
                try: ship = float((so[0].get("shippingCost") or {}).get("value") or 0)
                except (TypeError, ValueError): ship = 0.0
            qty = lot_qty(title)
            net = (price + ship) / qty
            if net < PRICE_FLOOR: continue
            if model not in comp_cache:
                comp_cache[model] = clean_comp_median(model)
                time.sleep(0.4)   # space comps.php calls — it 503s under burst
            med, n = comp_cache[model]
            if not med: continue
            disc = (med - net) / med * 100
            if disc < DISCOUNT_PCT: continue
            found += 1
            cond = it.get("condition","") or "?"
            url = (it.get("itemWebUrl") or "").split("?")[0]
            lot = f" (per-unit of {qty})" if qty > 1 else ""
            msg = (f"🔻 <b>DISCOUNT — Antminer {model.upper()}</b> ({cond})\n"
                   f"${net:,.0f}{lot}  vs sold comp ~${med:,.0f} median (n={n}, {COMP_DAYS}d)\n"
                   f"<b>−{disc:.0f}%</b> below comps\n{url}")
            if a.dry_run:
                print("\n"+msg)
            elif iid not in seen and sent < a.max:
                try:
                    if tg_send(msg): seen.add(iid); sent += 1; print("sent:", model, f"${net:,.0f} -{disc:.0f}%")
                except Exception as e: print("tg fail:", e)
    if not a.dry_run: save_seen(seen)
    print(f"\n{'[dry-run] ' if a.dry_run else ''}{found} discount(s) found; {0 if a.dry_run else sent} sent to Telegram.")

if __name__ == "__main__":
    main()
