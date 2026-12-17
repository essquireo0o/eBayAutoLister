// Regenerates the screenshots in this folder from the static wwwroot pages with invented data.
// Nothing here talks to the app, eBay or any other service: every /api/* call is answered from
// fixtures/, and any request that leaves 127.0.0.1 is dropped.
// Needs a global Playwright:  npm i -g playwright && npx playwright install chromium
//
//   node docs/screenshots/capture.mjs                      every sourcing screen
//   node docs/screenshots/capture.mjs deal-radar lot-analyzer
//   OUT=some/dir node docs/screenshots/capture.mjs         write somewhere else
import { pathToFileURL, fileURLToPath } from 'node:url';
import { execSync } from 'node:child_process';
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fx } from './fixtures/base.mjs';
import { shots } from './fixtures/sourcing.mjs';

const SOURCING = [
  'opportunity-finder', 'local-deals', 'deal-radar', 'snap-and-source', 'spend-my-budget', 'deal-pipeline',
  'restock-list', 'price-position', 'where-to-sell', 'auction-sniper', 'rising-now', 'lot-analyzer', 'ship-smart',
];

const here = path.dirname(fileURLToPath(import.meta.url));
const WWW = path.resolve(here, '../../ING eBay AutoLister/wwwroot');
const OUT = process.env.OUT ? path.resolve(process.env.OUT) : here;

const npmRoot = execSync('npm root -g').toString().trim();
const { chromium } = await import(pathToFileURL(path.join(npmRoot, 'playwright/index.mjs')).href);

const mime = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };
const server = http.createServer((req, res) => {
  let p = decodeURIComponent(req.url.split('?')[0]);
  if (p === '/') p = '/index.html';
  const file = path.join(WWW, p);
  if (file.startsWith(WWW + path.sep) && fs.existsSync(file) && fs.statSync(file).isFile()) {
    res.writeHead(200, { 'content-type': mime[path.extname(file)] || 'application/octet-stream' });
    res.end(fs.readFileSync(file));
  } else {
    res.writeHead(404);
    res.end();
  }
});
await new Promise(ok => server.listen(0, '127.0.0.1', ok));
const base = `http://127.0.0.1:${server.address().port}`;

const names = process.argv.slice(2).length ? process.argv.slice(2) : SOURCING;
fs.mkdirSync(OUT, { recursive: true });
const browser = await chromium.launch();
let failed = 0;
for (const name of names) {
  const shot = shots.find(s => s.name === name);
  if (!shot) throw new Error(`Unknown shot "${name}". Known: ${shots.map(s => s.name).join(', ')}`);
  // A fresh context per shot, so one screen's tabs and saved values never show up in the next.
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: 'light', permissions: ['notifications'] });
  await context.addInitScript(() => {
    window.Notification = class { static permission = 'granted'; static requestPermission() { return Promise.resolve('granted'); } };
  });
  await context.route('**/*', route => {
    const u = new URL(route.request().url());
    if (u.hostname !== '127.0.0.1') return route.abort();
    if (!u.pathname.startsWith('/api/')) return route.continue();
    const hit = shot.api?.[u.pathname] ?? fx[u.pathname] ?? {};
    const body = typeof hit === 'function' ? hit(u, route.request()) : hit;
    return route.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
  });
  const page = await context.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(process.env.DBG ? e.stack : e.message));
  try {
    await page.goto(`${base}/${shot.url ?? '#' + shot.name}`, { waitUntil: 'load' });
    await page.waitForTimeout(1200);
    if (shot.act) await shot.act(page);
    await page.waitForTimeout(700);
    const file = path.join(OUT, `${name}.png`);
    await page.screenshot({ path: file });
    console.log(name, Math.round(fs.statSync(file).size / 1024) + ' KB', errors.join(' | '));
  } catch (e) {
    failed++;
    console.log(name, 'FAILED', e.message.split('\n')[0], errors.join(' | '));
  }
  await context.close();
}
await browser.close();
server.close();
process.exitCode = failed ? 1 : 0;
