import { captureProductResearch } from './capture.mjs';
import { addPage, countRows, fileName, toCsv, toJson } from './export.mjs';
import { JOB_KEY } from './research.mjs';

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

function download(extension, data, mime) {
  if (!batch.length || busy) return;
  const url = URL.createObjectURL(new Blob([data], { type: mime }));
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName(batch, extension);
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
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

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'session' && changes[JOB_KEY]) showJob(changes[JOB_KEY].newValue);
});
void chrome.storage.session.get(JOB_KEY).then(values => showJob(values[JOB_KEY]));
void openBatch();
