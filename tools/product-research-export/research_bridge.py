import argparse
import datetime
import decimal
import json
import pathlib
import re
import sqlite3
import subprocess
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

PORT = 9476
PLAN_FILE = pathlib.Path(r'C:\INGListing\Data\research\claude_plan.json')  # written by BackgroundBots/comps_planner.py
LIMIT = 512 * 1024
MARKETPLACE_DB = pathlib.Path(r'C:\INGListing\Data\Marketplace.db')

def valid(condition):
    if not condition: raise ValueError('invalid snapshot')
def materialize(conn, owner, query, market, doc, stamp):
    conn.execute("""create table if not exists browser_research_comps (
    user_id integer not null, query_key text not null, marketplace text not null,
    row_index integer not null, title text not null, listing_url text not null,
    average_sold_price_cents integer, average_shipping_cents integer,
    total_units_sold integer, last_sold_date text, captured_at text not null,
    primary key(user_id,query_key,marketplace,row_index))""")
    conn.execute("""create index if not exists ix_browser_research_comps_listing
    on browser_research_comps(user_id,listing_url)""")
    conn.execute("""create index if not exists ix_browser_research_comps_title
    on browser_research_comps(user_id,title collate nocase)""")
    conn.execute('delete from browser_research_comps where user_id=? and query_key=? and marketplace=?',(owner,query,market))
    columns={key.casefold().strip():i for i,key in enumerate(doc['columns'])}
    def field(row, name):
        i=columns.get(name)
        values=row.get('values',[])
        return values[i].strip() if i is not None and i<len(values) else ''
    def money(value):
        m=re.match(r'^\$([0-9][0-9,]*\.[0-9]{2})(?:\s|$)',value)
        return int(decimal.Decimal(m[1].replace(',',''))*100) if m else None
    def qty(value):
        return int(value.replace(',','')) if re.fullmatch(r'\d{1,3}(?:,\d{3})+|\d+',value) else None
    def date(value):
        try: return datetime.datetime.strptime(value,'%b %d, %Y').date().isoformat()
        except ValueError: return None
    entries=[(owner,query,market,i,row['title'],row.get('listingUrl',''),
        money(field(row,'avg sold price')),money(field(row,'avg shipping')),qty(field(row,'total sold')),
        date(field(row,'date last sold')),stamp) for i,row in enumerate(doc['rows'])]
    conn.executemany('insert into browser_research_comps values(?,?,?,?,?,?,?,?,?,?,?)',entries)
    feed_sold_listings(conn, entries)
    return len(entries)


ITEM_ID = re.compile(r'/itm/(?:[^/?#]+/)?(\d{9,15})')
TITLE_JUNK = re.compile(r'^[\s,]*(?:preview full size image\s*)?', re.I)

def feed_sold_listings(conn, entries):
    """Owner 2026-12-27: "use my chrome scrapper for items - we need to build a giant database".
    Snapraisal prices from SoldListings (MarketplaceRepository), not from browser_research_comps, so
    every research row is also filed there: one sold comp per listing at eBay's displayed average sold
    price, dated at its last sale. ON CONFLICT DO NOTHING: an exact single-sale row from CompsAPI or
    another collector is never overwritten by an average."""
    has = conn.execute("select 1 from sqlite_master where type='table' and name='SoldListings'").fetchone()
    if not has: return 0
    now = datetime.datetime.now(datetime.timezone.utc).isoformat()
    rows = []
    for (_owner, query, _market, _i, title, url, price, ship, units, last_sold, _stamp) in entries:
        m = ITEM_ID.search(url or '')
        clean = TITLE_JUNK.sub('', title or '').strip()
        if not m or not price or price <= 0 or not clean or not last_sold: continue
        raw = json.dumps({'source': 'ebay-product-research', 'item_id': m[1], 'title': clean,
                          'avg_sold_price': price / 100, 'avg_shipping': None if ship is None else ship / 100,
                          'units_sold': units, 'last_sold': last_sold, 'query': query}, separators=(',', ':'))
        rows.append((m[1], clean, price / 100, None if ship is None else ship / 100, last_sold + 'T00:00:00+00:00',
                     'https://www.ebay.com/itm/' + m[1], query, now, raw))
    conn.executemany("""insert into SoldListings(ItemId,Title,Price,Shipping,SoldDate,ItemUrl,SearchKeyword,DateCollected,RawJson)
        values(?,?,?,?,?,?,?,?,?) on conflict(ItemId) do nothing""", rows)
    return len(rows)


def save_snapshot(raw, database=MARKETPLACE_DB):
    valid(len(raw)<=LIMIT)
    p=json.loads(raw)
    u=urlsplit(p['sourceUrl'])
    valid(u.scheme=='https' and u.hostname in ('ebay.com','www.ebay.com') and u.path.rstrip('/')=='/sh/research')
    params=parse_qs(u.query)
    valid(p['resultType'].upper()=='SOLD' and params.get('tabName',['SOLD'])[0].upper()=='SOLD')
    term=p['keyword'].strip()
    valid(2<=len(term)<=400)
    dt=datetime.datetime.fromisoformat(p['capturedAt'].replace('Z','+00:00')).astimezone(datetime.timezone.utc)
    valid(abs((datetime.datetime.now(datetime.timezone.utc)-dt).total_seconds())<=86400*30)
    rows=p['rows']; columns=p['columns']
    valid(isinstance(rows,list) and 0<len(rows)<=150 and isinstance(columns,list) and 1<=len(columns)<=35)
    valid(all(isinstance(x,str) and len(x)<=200 for x in columns))
    for row in rows:
        valid(isinstance(row,dict) and isinstance(row.get('title'),str) and len(row['title'])<=1000)
        valid(isinstance(row.get('values'),list) and len(row['values'])==len(columns) and all(isinstance(x,str) and len(x)<=2000 for x in row['values']))
        link=urlsplit(row.get('listingUrl') or '')
        valid(not link.geturl() or (link.scheme=='https' and link.hostname in ('www.ebay.com','ebay.com') and link.path.startswith('/itm/')))
    view={k:p[k] for k in ('capturedAt','sourceUrl','keyword','marketplace','resultType','pageNumber','columns','rows','stats') if k in p}
    with sqlite3.connect(database.as_uri()+'?mode=rw',uri=True,timeout=15) as c:
        owner=0  # Research comes from the configured owner Chrome profile.
        c.execute("""create table if not exists browser_research_snapshots (
    user_id integer not null, query_key text not null, marketplace text not null,
    captured_at text not null, row_count integer not null, payload text not null,
    primary key(user_id,query_key,marketplace))""")
        stamp=dt.isoformat()
        market=params.get('marketplace',['EBAY-US'])[0]
        valid(market=='EBAY-US')
        c.execute("""insert into browser_research_snapshots values(?,?,?,?,?,?)
    on conflict(user_id,query_key,marketplace) do update set captured_at=excluded.captured_at,
    row_count=excluded.row_count,payload=excluded.payload
    where excluded.captured_at>browser_research_snapshots.captured_at""",
    (owner,' '.join(term.casefold().split()),market,stamp,len(rows),json.dumps(view,separators=(',',':'))))
        q=' '.join(term.casefold().split())
        current=c.execute('select captured_at,payload from browser_research_snapshots where user_id=? and query_key=? and marketplace=?',(owner,q,market)).fetchone()
        count=materialize(c,owner,q,market,json.loads(current[1]),current[0])
    return count


def forward_snapshot(raw, host):
    key = pathlib.Path.home() / '.ssh' / 'ing_hetzner'
    command = [
        'ssh.exe', '-T', '-i', str(key), '-o', 'BatchMode=yes',
        '-o', 'IdentitiesOnly=yes', '-o', 'StrictHostKeyChecking=yes',
        '-o', 'ConnectTimeout=8', f'root@{host}',
        '/usr/local/sbin/ing-marketplace-research-import',
    ]
    try:
        result = subprocess.run(
            command, input=raw, capture_output=True, timeout=30,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise OSError('Marketplace server is unavailable') from exc
    if result.returncode == 22:
        raise ValueError('invalid snapshot')
    if result.returncode:
        raise OSError('Marketplace server rejected the write')
    try:
        return int(result.stdout)
    except ValueError as exc:
        raise OSError('Unexpected Marketplace server response') from exc


def serve(extension_id, remote_host=None):
    origin = 'chrome-extension://' + extension_id
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_): pass

        def respond(self, code, body=None):
            self.send_response(code)
            self.send_header('Access-Control-Allow-Origin', origin)
            self.send_header('Access-Control-Allow-Methods', 'GET, POST, OPTIONS')
            self.send_header('Access-Control-Allow-Headers', 'Content-Type')
            self.send_header('Cache-Control', 'no-store')
            result = b'' if body is None else json.dumps(body).encode()
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(result)))
            self.end_headers()
            self.wfile.write(result)

        def allowed(self):
            return self.path == '/v1/research' and self.headers.get('Origin') == origin

        def do_GET(self):
            # The comps planner's search list for the extension. Read-only, extension origin only.
            if self.path != '/v1/plan' or self.headers.get('Origin') not in (None, origin):
                self.respond(403, {'ok': False})
                return
            try:
                plan = json.loads(PLAN_FILE.read_text(encoding='utf-8'))
                terms = [t for t in plan.get('terms', []) if isinstance(t, str)][:200]
                self.respond(200, {'ok': True, 'updated': str(plan.get('updated', '')), 'terms': terms})
            except (OSError, ValueError):
                self.respond(200, {'ok': True, 'updated': '', 'terms': []})

        def do_OPTIONS(self):
            self.respond(204 if self.allowed() else 403)

        def do_POST(self):
            if not self.allowed():
                self.respond(403, {'ok': False})
                return
            try:
                size = int(self.headers.get('Content-Length', '0'))
                if not 0 < size <= LIMIT:
                    self.respond(413, {'ok': False})
                    return
                payload = self.rfile.read(size)
                rows = forward_snapshot(payload, remote_host) if remote_host else save_snapshot(payload)
                self.respond(200, {'ok': True, 'rows': rows})
            except (TypeError, KeyError, ValueError):
                self.respond(422, {'ok': False})
            except (OSError, sqlite3.Error):
                self.respond(503, {'ok': False})

    with ThreadingHTTPServer(('127.0.0.1', PORT), Handler) as server:
        server.serve_forever()

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('extension_id', nargs='?')
    parser.add_argument('--remote-host')
    parser.add_argument('--import-local', type=pathlib.Path)
    args = parser.parse_args()
    if args.import_local:
        try:
            print(save_snapshot(sys.stdin.buffer.read(LIMIT + 1), args.import_local))
        except (TypeError, KeyError, ValueError):
            sys.exit(22)
        except (OSError, sqlite3.Error):
            sys.exit(23)
    else:
        if not re.fullmatch(r'[a-p]{32}', args.extension_id or ''):
            parser.error('Invalid Chrome extension ID')
        if args.remote_host and not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9.-]{0,252}', args.remote_host):
            parser.error('Invalid Marketplace host')
        serve(args.extension_id, args.remote_host)
