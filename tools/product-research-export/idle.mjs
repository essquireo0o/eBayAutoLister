import { csvRows } from './export.mjs';
import { PRIORITY_TERMS } from './mining-models.mjs';

export const IDLE_SETTINGS = 'idle-research-settings';
export const IDLE_RESULTS = 'idle-research-state';
export const IDLE_ALARM = 'idle-product-research';
export const IDLE_SECONDS = 300;
// Minimum gap before a new idle search may start. Kept low so the miner sweep can
// chain model-to-model (see CHAIN_DELAY_MS in worker.mjs) instead of waiting for the
// 30s Chrome alarm floor. The real pace is one model per (capture time + chain delay).
export const SEARCH_INTERVAL_MS = 1_000;
const DAY = 24 * 60 * 60 * 1000;
export const ANTIQUE_TERMS = ['antique sterling silver flatware', 'antique pocket watch', 'antique transferware', 'antique brass candlesticks', 'vintage cast iron skillet', 'vintage fountain pen'];
export const DEFAULT_TERMS = [...ANTIQUE_TERMS, 'Panasonic Toughbook', 'Antminer ASIC miner', 'Canaan AvalonMiner', 'Fluke multimeter', 'Milwaukee M18 Fuel', 'Nintendo Switch OLED'];

const WEEK = 7 * DAY;
const DEMAND_WINDOW = 30 * DAY;
const MIN_HIGH_DEMAND = 10;
const key = value => String(value ?? '').trim().toLowerCase();
const soldHeading = value => /^(?:(?:total|qty|quantity|units?|items?|number of|no of) )?sold(?: (?:qty|quantity|units?|items?|count))?$/
  .test(key(value).replace(/[^\p{L} ]/gu, ' ').replace(/\s+/g, ' ').trim());

export function idleSettings(value) {
  const terms = Array.isArray(value?.terms) ? value.terms : DEFAULT_TERMS;
  const seen = new Set();
  const clean = terms.flatMap(term => {
    if (typeof term !== 'string') return [];
    const name = term.trim().replace(/\s+/g, ' ');
    if (name.length < 2 || name.length > 180 || seen.has(key(name))) return [];
    seen.add(key(name));
    return [name];
  }).slice(0, 20);
  return { enabled: value?.enabled !== false, terms: clean.length ? clean : [...DEFAULT_TERMS] };
}

// The sweep never stops: after finishing a full pass (all miners, then best-sellers) it
// restarts after only a short breather, so mining data for ingmining.com is always being
// refreshed and is always swept FIRST. Kept non-zero so a pass that somehow finds no work
// can't spin into a tight loop; the per-search randomized pacing is the anti-CAPTCHA control.
export const MINER_PASS_INTERVAL_MS = 3 * 60 * 1000;

// Position in the priority catalog. A finished pass restarts a few minutes later, so the
// price pages built from these searches are continuously kept fresh.
export function minerPriorityIndex(state, now = Date.now()) {
  const index = state.minerPriorityIndex;
  if (!Number.isInteger(index) || index < 0) return 0;
  if (index < PRIORITY_TERMS.length) return index;
  const finished = Number.isFinite(state.minerPassDoneAt) ? state.minerPassDoneAt : 0;
  return now - finished >= MINER_PASS_INTERVAL_MS ? 0 : PRIORITY_TERMS.length;
}

export function nextIdleSearch(settings, state = {}, now = Date.now()) {
  if (!settings.enabled || state.requiresSignIn) return null;
  if (Number.isFinite(state.attemptedAt) && now - state.attemptedAt < SEARCH_INTERVAL_MS) return null;
  // Honour the human-like randomized gap set after the previous search (anti-bot pacing).
  if (Number.isFinite(state.nextAllowedAt) && now < state.nextAllowedAt) return null;
  const priority = PRIORITY_TERMS[minerPriorityIndex(state)];
  if (priority) return priority;
  if (state.scans?.length) {
    const checked = new Set(state.scans.map(scan => key(scan.term)));
    const next = settings.terms.find(term => ANTIQUE_TERMS.includes(term) && !checked.has(key(term)) && key(term) !== key(state.lastTerm));
    if (next) return next;
  }
  const last = settings.terms.findIndex(term => key(term) === key(state.lastTerm));
  return settings.terms[(last + 1) % settings.terms.length];
}

function units(value) {
  const raw = key(value).replace(/\s+(?:units?\s+)?sold$/, '');
  if (!/^(?:\d+|\d{1,3}(?:[,\s]\d{3})+)$/.test(raw)) return null;
  const n = Number(raw.replace(/[,\s]/g, ''));
  return Number.isSafeInteger(n) && n > 0 ? n : null;
}

function soldDate(value) {
  const match = /^([a-z]{3})\s+(\d{1,2}),\s+(\d{4})$/i.exec(String(value || '').trim());
  if (!match) return '';
  const month = ['jan','feb','mar','apr','may','jun','jul','aug','sep','oct','nov','dec'].indexOf(match[1].toLowerCase());
  if (month < 0) return '';
  const day = Number(match[2]);
  const date = new Date(Date.UTC(Number(match[3]), month, day));
  return date.getUTCDate() === day ? date.toISOString().slice(0, 10) : '';
}

function recentlySold(item, now) {
  const latest = Date.parse(item.lastSoldDate);
  const today = new Date(now).setUTCHours(0, 0, 0, 0);
  return Number.isFinite(latest) && latest <= today && today - latest <= DEMAND_WINDOW;
}

export function toIdleScan(term, page, now = Date.now()) {
  const checkedAt = new Date(now).toISOString();
  if (!page) return { term, checkedAt, siteSorted: false, items: [] };
  const total = page.columns.findIndex(soldHeading);
  const price = page.columns.findIndex(label => /(?:avg|average)?\s*sold price|^price$/i.test(label));
  const details = page.columns.findIndex(label => label === 'Displayed details');
  const date = page.columns.findIndex(label => /^(?:date last sold|last sold(?: date)?|date sold|sold date)$/i.test(label.trim()));
  const items = page.rows.flatMap(row => {
    const displayed = row.values[details] ?? '';
    const line = displayed.split('\n').find(line => /^(?:total sold:\s*[\d,\s]+|[\d,\s]+(?: units?)? sold)$/i.test(line.trim()));
    const sold = units(total >= 0 ? row.values[total] : line?.replace(/^total sold:\s*/i, ''));
    return !sold || !row.title ? [] : [{
      title: row.title, url: row.listingUrl, sold, price: row.values[price] || '', term, checkedAt, lastSoldDate: soldDate(row.values[date]),
    }];
  });
  return { term, checkedAt, siteSorted: page.siteSorted === true, items };
}

export function storeIdleScan(scans, scan, settings, now = Date.now()) {
  const allowed = new Set(settings.terms.map(key));
  return [scan, ...(scans ?? []).filter(old => key(old.term) !== key(scan.term) &&
    allowed.has(key(old.term)) && now - Date.parse(old.checkedAt) <= WEEK)];
}

export function rankIdleItems(scans, settings, now = Date.now()) {
  const allowed = new Set(settings.terms.map(key));
  const seen = new Map();
  for (const scan of scans ?? []) {
    if (!allowed.has(key(scan.term)) || now - Date.parse(scan.checkedAt) > WEEK) continue;
    for (const item of scan.items) {
      if (item.sold < MIN_HIGH_DEMAND || !recentlySold(item, now)) continue;
      const id = item.url.match(/\/itm\/(?:[^/]+\/)?(\d+)/)?.[1] || key(item.title);
      const old = seen.get(id);
      if (!old || item.sold > old.sold || (item.sold === old.sold && item.checkedAt > old.checkedAt)) seen.set(id, item);
    }
  }
  return [...seen.values()].sort((a, b) => b.sold - a.sold || b.checkedAt.localeCompare(a.checkedAt) || a.title.localeCompare(b.title));
}

export function antiqueDemand(scans, settings, now = Date.now()) {
  const terms = new Set(settings.terms.map(key));
  return (scans ?? []).filter(scan => terms.has(key(scan.term)) &&
    (/\b(?:antique|vintage)\b/i.test(scan.term)) && now - Date.parse(scan.checkedAt) <= WEEK)
    .map(scan => ({
      term: scan.term,
      recent: new Set(scan.items.filter(item => recentlySold(item, now)).map(item => item.url || key(item.title))).size,
    }))
    .sort((a, b) => b.recent - a.recent || a.term.localeCompare(b.term));
}

export function idleCsv(items) {
  return csvRows([
    ['Rank', 'Item title', 'Total sold', 'Displayed sold price', 'Last sold date', 'Research keyword', 'Captured at (UTC)', 'eBay item URL'],
    ...items.map((item, i) => [i + 1, item.title, item.sold, item.price, item.lastSoldDate, item.term, item.checkedAt, item.url]),
  ]);
}

// Sort the current eBay results through the visible column control if present.
export function sortProductResearchBySold(previousClicks) {
  const main = document.querySelector('main, [role="main"], #mainContent') || document.body;
  const visible = element => !!element?.getClientRects().length && getComputedStyle(element).visibility === 'visible' &&
    !element.closest('[hidden], [aria-hidden="true"]');
  const headers = [...main.querySelectorAll('thead th, [role="columnheader"]')].filter(visible);
  const total = headers.find(header => /^(?:(?:total|units?|items?|quantity) )?sold(?:\b|$)/i.test(header.innerText.trim()) &&
    !/\b(price|date|last|through)\b/i.test(header.innerText.trim()));
  if (!total) return 'missing';
  const button = [...total.querySelectorAll('button, [role="button"]')].find(visible) ||
    (total.matches('button, [role="button"]') ? total : null);
  const direction = total.getAttribute('aria-sort') || button?.getAttribute('aria-sort');
  if (direction === 'descending') return 'sorted';
  if (!button || button.disabled || button.getAttribute('aria-disabled') === 'true' ||
      previousClicks >= 2 || (previousClicks > 0 && direction !== 'ascending')) return 'missing';
  button.click();
  return 'clicked';
}
