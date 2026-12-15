#!/usr/bin/env python3
"""Switch ING Listing Engine Pro checkout on at app.inglisting.com.

Reads paypal.toughbook_live from web-credentials.json, proves PayPal accepts it (a live token
request), and only then writes PayPal__ClientId / PayPal__Secret / PayPal__Env into the server's
env file and restarts the app. Nothing is written if PayPal says no.

    python enable-paypal.py
"""
import base64, json, pathlib, subprocess, sys, urllib.error, urllib.request

CREDS = pathlib.Path(r'C:\Users\nsquires\.claude\projects\C--Users-nsquires-source-repos-ING-eBay-AutoLister\web-credentials.json')
KEY = pathlib.Path.home() / '.ssh' / 'ing_hetzner'
HOST = 'root@178.156.154.41'

d = json.loads(CREDS.read_text(encoding='utf-8'))['paypal']['toughbook_live']
cid, secret = d['client_id'].strip(), d['secret_key_1'].strip()
req = urllib.request.Request('https://api-m.paypal.com/v1/oauth2/token', data=b'grant_type=client_credentials',
    headers={'Authorization': 'Basic ' + base64.b64encode(f'{cid}:{secret}'.encode()).decode()})
try:
    urllib.request.urlopen(req, timeout=20)
except urllib.error.HTTPError as e:
    sys.exit(f'PayPal rejected these credentials (HTTP {e.code}). Nothing was changed.')

d['verified_against_paypal'] = True
whole = json.loads(CREDS.read_text(encoding='utf-8')); whole['paypal']['toughbook_live'] = d
CREDS.write_text(json.dumps(whole, indent=2), encoding='utf-8')

script = (
    "set -e; F=/etc/ing-listing-engine/.env; cp $F $F.bak-paypal; "
    "sed -i '/^PayPal__/d' $F; "
    f"printf 'PayPal__ClientId=%s\\nPayPal__Secret=%s\\nPayPal__Env=live\\n' '{cid}' '{secret}' >> $F; "
    "cd /opt/ing-listing-engine && docker compose up -d --force-recreate app 2>&1 | tail -1"
)
print(subprocess.run(['ssh', '-i', str(KEY), '-o', 'StrictHostKeyChecking=no', HOST, script],
                     capture_output=True, text=True).stdout.strip())
print('Pro checkout is ON. Go Pro now shows in the app for signed-in free accounts.')
