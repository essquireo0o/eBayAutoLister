import argparse
import json
import pathlib
import re
import subprocess
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = 9476
LIMIT = 512 * 1024
REMOTE_IMPORT = r'''
import datetime,json,sqlite3,sys
from urllib.parse import urlsplit,parse_qs
db='/var/lib/docker/volumes/ing-listing-engine_ing-listing-data/_data/ING AutoLister/App_Data/ing_listing_engine.db'
def valid(condition):
 if not condition: raise ValueError('invalid snapshot')
try:
 raw=sys.stdin.buffer.read(524289)
 valid(len(raw)<=524288)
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
 with sqlite3.connect('file:'+db+'?mode=rw',uri=True,timeout=15) as c:
  owner=c.execute('select id from users where lower(email)=?',('ns@ingmining.com',)).fetchone()
  valid(owner is not None)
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
    (owner[0],' '.join(term.casefold().split()),market,stamp,len(rows),json.dumps(view,separators=(',',':'))))
 print(json.dumps({'ok':True,'rows':len(rows)}))
except (ValueError,KeyError,TypeError):
 print(json.dumps({'ok':False,'invalid':True}))
'''

def serve(extension_id):
    origin = 'chrome-extension://' + extension_id
    ssh = ['ssh.exe', '-i', str(pathlib.Path.home()/'.ssh'/'ing_hetzner'),
           '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=8', '-o', 'StrictHostKeyChecking=yes',
           'root@178.156.154.41']
    # The remote command is constant. Page data travels as JSON over stdin.
    import shlex
    command = 'python3 -c ' + shlex.quote(REMOTE_IMPORT)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_): pass

        def respond(self, code, body=None):
            self.send_response(code)
            self.send_header('Access-Control-Allow-Origin', origin)
            self.send_header('Access-Control-Allow-Methods', 'POST, OPTIONS')
            self.send_header('Access-Control-Allow-Headers', 'Content-Type')
            self.send_header('Cache-Control', 'no-store')
            result = b'' if body is None else json.dumps(body).encode()
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(result)))
            self.end_headers()
            self.wfile.write(result)

        def allowed(self):
            return self.path == '/v1/research' and self.headers.get('Origin') == origin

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
                proc = subprocess.run(ssh + [command], input=payload, capture_output=True, timeout=30,
                                      creationflags=subprocess.CREATE_NO_WINDOW)
                if proc.returncode:
                    self.respond(503, {'ok': False})
                    return
                answer = json.loads(proc.stdout)
                self.respond(200 if answer.get('ok') else 422, answer)
            except (OSError, ValueError, subprocess.TimeoutExpired):
                self.respond(503, {'ok': False})

    with ThreadingHTTPServer(('127.0.0.1', PORT), Handler) as server:
        server.serve_forever()

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('extension_id')
    args = parser.parse_args()
    if not re.fullmatch(r'[a-p]{32}', args.extension_id):
        parser.error('Invalid Chrome extension ID')
    serve(args.extension_id)
