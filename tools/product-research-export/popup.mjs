import { captureProductResearch } from './capture.mjs';
import { addPage, countRows, fileName, toCsv, toJson } from './export.mjs';
import { JOB_KEY } from './research.mjs';
import { IDLE_RESULTS, IDLE_SETTINGS, antiqueDemand, idleCsv, idleSettings, rankIdleItems } from './idle.mjs';

const idleEnabled = document.getElementById('idle-enabled');
const idleTerms = document.getElementById('idle-terms');
const idleStatus = document.getElementById('idle-status');
const topSellers = document.getElementById('top-sellers');
const downloadTop = document.getElementById('download-top');
const saveTerms = document.getElementById('save-terms');
let preferences = idleSettings();
let idleReport = {};
let ranked = [];

const automatic = document.getElementById('automatic');
const keyword = document.getElementById('keyword');
const format = document.getElementById('format');
const start = document.getElementById('start');
const automaticStatus = document.getElementById('automatic-status');

const capture = document.getElementById('capture');
const csv = document.getElementById('csv');
const json = document.getElementById('json');
const clear = document.getElementById('clear');
const count = document.getElementById('count');
const status = document.getElementById('status');
let tabId;
let key;
let batch = [];
let busy = false;
let clearArmed = false;

function message(value, error = false) {
  status.textContent = value;
  status.dataset.error = String(error);
}

function render() {
  const rows = countRows(batch);
  count.textContent = batch.length + (batch.length === 1 ? ' page' : ' pages') + ' · ' + rows + (rows === 1 ? ' row' : ' rows');
  capture.disabled = !key || busy;
  csv.disabled = json.disabled = clear.disabled = busy || !rows;
  clear.textContent = clearArmed ? 'Confirm clear' : 'Clear batch';
}

async function openBatch() {
  try {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (!Number.isInteger(tab?.id)) throw new Error('No active Chrome tab.');
    tabId = tab.id;
    const storageKey = 'research-tab-' + tabId;
    const stored = await chrome.storage.session.get(storageKey);
    if (Array.isArray(stored[storageKey])) batch = stored[storageKey];
    key = storageKey;
    message(batch.length ? 'Batch restored for this tab.' : 'Ready to capture.');
  } catch {
    message('Could not open the tab or load its batch. Close this popup and try again.', true);
  }
  render();
}

capture.addEventListener('click', async () => {
  if (!key || busy) return;
  busy = true;
  clearArmed = false;
  render();
  message('Reading the visible research results…');
  try {
    const [reply] = await chrome.scripting.executeScript({ target: { tabId }, func: captureProductResearch });
    const result = reply?.result;
    if (result?.error) {
      message(result.error, true);
      return;
    }
    if (!result?.page?.rows?.length) {
      message('No visible Product Research results were returned.', true);
      return;
    }
    const updated = addPage(batch, result.page);
    if (updated === batch) {
      message('This page is already in the batch. Open the next page to add more results.');
      return;
    }
    await chrome.storage.session.set({ [key]: updated });
    batch = updated;
    const n = result.page.rows.length;
    message('Captured ' + n + (n === 1 ? ' result.' : ' results.') +
      (result.page.keyword ? ' Search: ' + result.page.keyword : ''));
  } catch {
    message('Could not capture this page. Open Product Research, wait for the results, and try again. If the batch is large, download it and start a new batch.', true);
  } finally {
    busy = false;
    render();
  }
});

function saveDownload(filename, data, mime) {
  const url = URL.createObjectURL(new Blob([data], { type: mime }));
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function download(extension, data, mime) {
  if (!batch.length || busy) return;
  saveDownload(fileName(batch, extension), data, mime);
  clearArmed = false;
  message('Sent ' + countRows(batch) + ' results to Chrome Downloads.');
  render();
}

csv.addEventListener('click', () => download('csv', toCsv(batch), 'text/csv;charset=utf-8'));
json.addEventListener('click', () => download('json', toJson(batch), 'application/json;charset=utf-8'));
clear.addEventListener('click', async () => {
  if (!clearArmed) {
    clearArmed = true;
    message('Confirm to clear the captured pages from this tab’s batch.');
    render();
    return;
  }
  busy = true;
  render();
  try {
    await chrome.storage.session.remove(key);
    batch = [];
    message('Batch cleared.');
  } catch {
    message('Could not clear the batch. Try again.', true);
  } finally {
    clearArmed = false;
    busy = false;
    render();
  }
});

function showJob(job) {
  if (!job) return;
  const running = job.status === 'running' && job.deadline > Date.now();
  start.disabled = keyword.disabled = format.disabled = running;
  start.textContent = running ? 'Searching Product Research…' : 'Search sold results and download';
  automaticStatus.textContent = job.status === 'running' && !running
    ? 'The previous search expired. Try again.' : job.detail;
  automaticStatus.dataset.error = String(job.status === 'error');
}

automatic.addEventListener('submit', async event => {
  event.preventDefault();
  if (start.disabled) return;
  const request = { type: 'start-research', keyword: keyword.value, format: format.value };
  start.disabled = true;
  automaticStatus.textContent = 'Starting the search…';
  automaticStatus.dataset.error = 'false';
  try {
    const response = await chrome.runtime.sendMessage(request);
    if (!response?.ok) throw new Error(response?.error || 'The search could not start.');
  } catch (error) {
    start.disabled = false;
    automaticStatus.textContent = error.message;
    automaticStatus.dataset.error = 'true';
  }
});

function showIdle() {
  idleEnabled.checked = preferences.enabled;
  ranked = rankIdleItems(idleReport.scans, preferences);
  idleStatus.textContent = preferences.enabled
    ? idleReport.detail || 'Waiting for the first background search.'
    : 'Background research is off.';
  topSellers.replaceChildren();
  document.getElementById('demand-status').textContent = ranked.length
    ? ranked.length + ' qualifying listings across checked searches.' : 'No high-demand listings from the latest scans yet.';
  const antiques = antiqueDemand(idleReport.scans, preferences);
  const antiqueList = document.getElementById('antique-demand');
  antiqueList.replaceChildren();
  document.getElementById('antique-status').textContent = antiques.length
    ? 'Recent sold listings by search, highest first.' : 'Waiting for antique research.';
  for (const item of antiques) {
    const row = document.createElement('li');
    row.textContent = item.term + ' · ' + item.recent + ' recently sold listings';
    antiqueList.append(row);
  }
  for (const item of ranked.slice(0, 10)) {
    const li = document.createElement('li');
    const title = document.createElement(item.url.startsWith('https://') ? 'a' : 'span');
    title.textContent = item.title;
    if (title.tagName === 'A') {
      title.href = item.url;
      title.target = '_blank';
      title.rel = 'noopener noreferrer';
    }
    const meta = document.createElement('small');
    meta.textContent = item.sold.toLocaleString() + ' sold' + (item.price ? ' · ' + item.price : '') + ' · Last sold ' + item.lastSoldDate + ' · ' + item.term;
    li.append(title, meta);
    topSellers.append(li);
  }
  downloadTop.disabled = ranked.length === 0;
}

async function saveIdleSettings(next) {
  try {
    preferences = idleSettings(next);
    await chrome.storage.local.set({ [IDLE_SETTINGS]: preferences });
    showIdle();
  } catch {
    idleStatus.textContent = 'Chrome could not save the idle settings. Try again.';
  }
}

idleEnabled.addEventListener('change', () => saveIdleSettings({ ...preferences, enabled: idleEnabled.checked }));
saveTerms.addEventListener('click', async () => {
  const terms = idleTerms.value.split(/\r?\n/);
  await saveIdleSettings({ ...preferences, terms });
  idleTerms.value = preferences.terms.join('\n');
});
downloadTop.addEventListener('click', () => {
  if (ranked.length) saveDownload('ebay-top-sellers-' + new Date().toISOString().slice(0, 10) + '.csv',
    idleCsv(ranked), 'text/csv;charset=utf-8');
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'session' && changes[JOB_KEY]) showJob(changes[JOB_KEY].newValue);
  if (area !== 'local') return;
  if (changes['browser-research-sync-status']) document.getElementById('sync-status').textContent = changes['browser-research-sync-status'].newValue;
  if (changes[IDLE_SETTINGS]) {
    preferences = idleSettings(changes[IDLE_SETTINGS].newValue);
    if (document.activeElement !== idleTerms) idleTerms.value = preferences.terms.join('\n');
  }
  if (changes[IDLE_RESULTS]) idleReport = changes[IDLE_RESULTS].newValue ?? {};
  if (changes[IDLE_SETTINGS] || changes[IDLE_RESULTS]) showIdle();
});
void chrome.storage.local.get([IDLE_SETTINGS, IDLE_RESULTS, 'browser-research-sync-status']).then(values => {
  if (values['browser-research-sync-status']) document.getElementById('sync-status').textContent = values['browser-research-sync-status'];
  preferences = idleSettings(values[IDLE_SETTINGS]);
  idleReport = values[IDLE_RESULTS] ?? {};
  idleTerms.value = preferences.terms.join('\n');
  showIdle();
});
void chrome.storage.session.get(JOB_KEY).then(values => showJob(values[JOB_KEY]));
void openBatch();
