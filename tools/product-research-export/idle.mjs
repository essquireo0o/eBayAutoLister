import { csvRows } from './export.mjs';

export const IDLE_SETTINGS = 'idle-research-settings';
export const IDLE_RESULTS = 'idle-research-state';
export const IDLE_ALARM = 'idle-product-research';
export const IDLE_SECONDS = 300;
export const SEARCH_INTERVAL_MS = 30 * 60 * 1000;
export const DEFAULT_TERMS = ['Panasonic Toughbook', 'Antminer ASIC miner', 'Canaan AvalonMiner', 'Fluke multimeter', 'Milwaukee M18 Fuel', 'Nintendo Switch OLED'];

const WEEK = 7 * 24 * 60 * 60 * 1000;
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

export function nextIdleSearch(settings, state = {}, machine, now = Date.now()) {
  if (!settings.enabled || !['idle', 'locked'].includes(machine) || state.requiresSignIn) return null;
  if (Number.isFinite(state.attemptedAt) && now - state.attemptedAt < SEARCH_INTERVAL_MS) return null;
  const last = settings.terms.findIndex(term => key(term) === key(state.lastTerm));
  return settings.terms[(last + 1) % settings.terms.length];
}

function units(value) {
  const raw = key(value).replace(/\s+(?:units?\s+)?sold$/, '');
  if (!/^(?:\d+|\d{1,3}(?:[,\s]\d{3})+)$/.test(raw)) return null;
  const n = Number(raw.replace(/[,\s]/g, ''));
  return Number.isSafeInteger(n) && n > 0 ? n : null;
}

export function toIdleScan(term, page, now = Date.now()) {
  const checkedAt = new Date(now).toISOString();
  if (!page) return { term, checkedAt, siteSorted: false, items: [] };
  const total = page.columns.findIndex(soldHeading);
  const price = page.columns.findIndex(label => /(?:avg|average)?\s*sold price|^price$/i.test(label));
  const details = page.columns.findIndex(label => label === 'Displayed details');
  const items = page.rows.flatMap(row => {
    const displayed = row.values[details] ?? '';
    const line = displayed.split('\n').find(line => /^(?:total sold:\s*[\d,\s]+|[\d,\s]+(?: units?)? sold)$/i.test(line.trim()));
    const sold = units(total >= 0 ? row.values[total] : line?.replace(/^total sold:\s*/i, ''));
    return !sold || !row.title ? [] : [{
      title: row.title, url: row.listingUrl, sold, price: row.values[price] || '', term, checkedAt,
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
      const id = item.url.match(/\/itm\/(?:[^/]+\/)?(\d+)/)?.[1] || key(item.title);
      const old = seen.get(id);
      if (!old || item.sold > old.sold || (item.sold === old.sold && item.checkedAt > old.checkedAt)) seen.set(id, item);
    }
  }
  return [...seen.values()].sort((a, b) => b.sold - a.sold || b.checkedAt.localeCompare(a.checkedAt) || a.title.localeCompare(b.title));
}

export function idleCsv(items) {
  return csvRows([
    ['Rank', 'Item title', 'Total sold', 'Displayed sold price', 'Research keyword', 'Captured at (UTC)', 'eBay item URL'],
    ...items.map((item, i) => [i + 1, item.title, item.sold, item.price, item.term, item.checkedAt, item.url]),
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
