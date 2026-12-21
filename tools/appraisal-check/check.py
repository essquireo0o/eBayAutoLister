#!/usr/bin/env python3
"""Live appraisal accuracy check. Runs ON the hosted box.

For each item in items.json it asks the real product (POST /api/snap, the call Snapraisal makes) what the
item is worth, and compares the answer with a reference built from actual recent sales of exactly that item in
Marketplace.db (strict title match, broken/parts rows removed).

A price PASSES when it is within 25% of the reference median or inside the middle half of real sales.
Nothing is written to the product: it signs in as a dedicated check account and only reads prices.

Outputs (OUT dir): latest.json, latest.md, history.jsonl.
Account: /etc/ing-listing-engine/appraisal-check.env (APPRAISAL_EMAIL, APPRAISAL_PASSWORD), root-only.
"""
import http.cookiejar
import json
import os
import re
import sqlite3
import statistics
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
BASE = os.environ.get("APPRAISAL_BASE", "https://app.inglisting.com")
DB = os.environ.get("APPRAISAL_DB", "/srv/ing-marketplace/Marketplace.db")
OUT = Path(os.environ.get("APPRAISAL_OUT", "/var/lib/ing-appraisal-check"))
ENV = Path(os.environ.get("APPRAISAL_ENV", "/etc/ing-listing-engine/appraisal-check.env"))
DAYS = 120
MIN_REFERENCE = 10
BROKEN = re.compile(r"\b(for parts|parts only|parts|repair|broken|not working|as[- ]is|untested|read desc\w*|"
                    r"lot of|empty box|box only|manual only|locked|cracked|damaged|faulty|defective|spares|no power)\b", re.I)


def reference(db, item):
    """Real sales of exactly this item: every `must` word, one of `any`, none of `not`, not broken."""
    words = " ".join('"%s"' % w.replace('"', "") for w in item["must"])
    since = (datetime.now(timezone.utc) - timedelta(days=DAYS)).isoformat()
    rows = db.execute(
        "select s.Title, s.Price from SoldTitles t join SoldListings s on s.rowid = t.rowid "
        "where SoldTitles match ? and s.SoldDate >= ? and s.Price > 0 limit 4000", (words, since)).fetchall()
    prices = []
    for title, price in rows:
        low = title.lower()
        if BROKEN.search(low):
            continue
        if item.get("any") and not any(a in low for a in item["any"]):
            continue
        if any(n in low for n in item.get("not", [])):
            continue
        prices.append(float(price))
    if len(prices) < MIN_REFERENCE:
        return {"n": len(prices)}
    prices.sort()
    q = statistics.quantiles(prices, n=4)
    return {"n": len(prices), "median": round(statistics.median(prices), 2), "p25": round(q[0], 2), "p75": round(q[2], 2)}


class Engine:
    def __init__(self):
        self.jar = http.cookiejar.CookieJar()
        self.http = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar))
        self.token = ""

    def call(self, path, body=None, timeout=90):
        headers = {"Accept": "application/json", "User-Agent": "ing-appraisal-check"}
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
            if self.token:
                headers["X-CSRF-Token"] = self.token
        req = urllib.request.Request(BASE + path, data=data, headers=headers)
        try:
            with self.http.open(req, timeout=timeout) as r:
                return r.status, json.loads(r.read().decode() or "null")
        except urllib.error.HTTPError as e:
            text = e.read().decode("utf-8", "replace")
            try:
                return e.code, json.loads(text)
            except ValueError:
                return e.code, {"error": text[:200]}

    def csrf(self):
        _, body = self.call("/api/auth/csrf")
        self.token = (body or {}).get("token", "")

    def sign_in(self, email, password):
        self.csrf()
        status, body = self.call("/api/auth/sign-in", {"email": email, "password": password})
        if status != 200:
            raise SystemExit(f"sign-in failed: HTTP {status} {json.dumps(body)[:200]}")
        self.csrf()

    def snap(self, title):
        started = time.time()
        status, body = self.call("/api/snap", {"title": title})
        body = body if isinstance(body, dict) else {}
        get = lambda k: body.get(k, body.get(k[0].upper() + k[1:]))
        return {"http": status, "price": get("resalePrice"), "comps": get("compCount") or 0, "tier": get("evidenceTier") or "",
                "pricedAs": get("pricedAs") or get("item") or "", "low": get("compLow"), "high": get("compHigh"),
                "seconds": round(time.time() - started, 1),
                "error": "" if status == 200 else str(body.get("error") or body.get("title") or body)[:160]}


def verdict(ref, got):
    if "median" not in ref:
        return "no-reference"
    price = got["price"]
    if not isinstance(price, (int, float)) or price <= 0:
        return "no-price"
    miss = abs(price - ref["median"]) / ref["median"]
    if miss <= 0.25 or ref["p25"] <= price <= ref["p75"]:
        return "ok"
    return "gross" if miss > 0.5 else "miss"


def main():
    env = dict(line.strip().split("=", 1) for line in ENV.read_text().splitlines() if "=" in line and not line.startswith("#"))
    items = json.loads((HERE / "items.json").read_text(encoding="utf-8"))
    if len(sys.argv) > 1:
        items = [i for i in items if i["id"] in sys.argv[1:]]
    db = sqlite3.connect(f"file:{DB}?mode=ro", uri=True, timeout=60)
    engine = Engine()
    engine.sign_in(env["APPRAISAL_EMAIL"], env["APPRAISAL_PASSWORD"])
    rows = []
    for item in items:
        ref = reference(db, item)
        got = engine.snap(item["title"])
        if got["http"] in (400, 403) and "csrf" in got["error"].lower():
            engine.csrf()
            got = engine.snap(item["title"])
        v = verdict(ref, got)
        miss = round((got["price"] - ref["median"]) / ref["median"], 3) if v in ("ok", "miss", "gross") else None
        rows.append({"id": item["id"], "title": item["title"], "verdict": v, "miss": miss, "reference": ref, "engine": got})
        print(f"{v:13} {item['id']:26} engine={got['price']} ref={ref.get('median')} n={ref.get('n')} comps={got['comps']} {got['error']}", flush=True)
        time.sleep(1.5)
    scored = [r for r in rows if r["verdict"] in ("ok", "miss", "gross", "no-price")]
    count = lambda v: sum(r["verdict"] == v for r in rows)
    summary = {
        "at": datetime.now(timezone.utc).isoformat(timespec="seconds"), "base": BASE, "items": len(rows), "scored": len(scored),
        "ok": count("ok"), "miss": count("miss"), "gross": count("gross"), "no_price": count("no-price"), "no_reference": count("no-reference"),
        "accuracy": round(count("ok") / len(scored), 3) if scored else None,
        "median_abs_miss": round(statistics.median(abs(r["miss"]) for r in rows if r["miss"] is not None), 3) if any(r["miss"] is not None for r in rows) else None,
    }
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "latest.json").write_text(json.dumps({"summary": summary, "rows": rows}, indent=1))
    with (OUT / "history.jsonl").open("a") as f:
        f.write(json.dumps(summary) + "\n")
    bad = sorted((r for r in rows if r["verdict"] in ("gross", "miss", "no-price")), key=lambda r: -abs(r["miss"] or 9))
    lines = [f"# Live appraisal accuracy: {summary['ok']} of {summary['scored']} right ({(summary['accuracy'] or 0):.0%})", "",
             f"Checked {summary['at']} against {BASE}. Right = within 25% of the median of real recent sales of that exact item, "
             "or inside the middle half of those sales.", "",
             "| Item | App said | Real sales median | Middle half | Sales | Off by | Comps used | Result |", "|---|---|---|---|---|---|---|---|"]
    for r in bad + [r for r in rows if r not in bad]:
        ref, got = r["reference"], r["engine"]
        lines.append(f"| {r['title']} | {got['price']} | {ref.get('median', '')} | {ref.get('p25', '')} to {ref.get('p75', '')} | {ref.get('n')} | "
                     f"{'' if r['miss'] is None else format(r['miss'], '+.0%')} | {got['comps']} | {r['verdict']} |")
    (OUT / "latest.md").write_text("\n".join(lines) + "\n")
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
