import { captureProductResearch } from './capture.mjs';
import { addPage, fileName, toCsv, toJson } from './export.mjs';
import { JOB_KEY, JOB_TIMEOUT_MS, RESEARCH_URL, readRequest, sameKeyword, submitProductResearch } from './research.mjs';

let running = false;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const save = job => chrome.storage.session.set({ [JOB_KEY]: job });

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (message?.type !== 'start-research' || sender.id !== chrome.runtime.id ||
      sender.url !== chrome.runtime.getURL('popup.html')) return;
  if (running) {
    reply({ error: 'A Product Research search is already running.' });
    return;
  }
  try {
    const request = readRequest(message);
    running = true;
    void run(request);
    reply({ ok: true });
  } catch (error) {
    reply({ error: error.message });
  }
});

async function execute(tabId, func, args = []) {
  let tab;
  try { tab = await chrome.tabs.get(tabId); }
  catch { throw new Error('The Product Research tab was closed. Start a new search to try again.'); }
  if (tab.status !== 'complete') return null;
  try {
    const [injection] = await chrome.scripting.executeScript({ target: { tabId }, func, args });
    return injection?.result ?? null;
  } catch {
    // The page can unload between tabs.get and injection when eBay submits the form.
    const latest = await chrome.tabs.get(tabId).catch(() => null);
    if (!latest) throw new Error('The Product Research tab was closed. Start a new search to try again.');
    if (latest.status === 'loading') return null;
    throw new Error('Open the eBay tab and sign in or finish any verification it requests, then run the search again.');
  }
}

async function run({ keyword, format }) {
  const deadline = Date.now() + JOB_TIMEOUT_MS;
  let job = { status: 'running', keyword, format, deadline, detail: 'Opening eBay Product Research…' };
  try {
    await save(job);
    const tab = await chrome.tabs.create({ active: true });
    if (!Number.isInteger(tab.id)) throw new Error('Chrome could not open Product Research.');
    job = { ...job, tabId: tab.id, detail: 'Waiting for the Product Research form…' };
    await save(job);
    await chrome.tabs.update(tab.id, { url: RESEARCH_URL });
    let submitted = false;
    while (Date.now() < deadline) {
      if (!submitted) {
        const state = await execute(tab.id, submitProductResearch, [keyword]);
        if (state === 'blocked') throw new Error('eBay needs you to sign in or finish verification. Use the tab that opened, then try again.');
        if (state === 'submitted') {
          submitted = true;
          job = { ...job, detail: 'Search submitted. Waiting for sold results…' };
          await save(job);
        }
      } else {
        const result = await execute(tab.id, captureProductResearch);
        if (result?.state === 'empty') {
          await save({ ...job, status: 'done', detail: 'eBay returned no sold results for ' + keyword + '.' });
          return;
        }
        if (result?.state === 'wrong-page' || result?.state === 'blocked') {
          throw new Error('eBay left Product Research. Check the browser tab, then run the search again.');
        }
        if (result?.page?.rows?.length && sameKeyword(result.page.keyword, keyword)) {
          const page = { ...result.page, resultType: result.page.resultType || 'SOLD' };
          const key = 'research-tab-' + tab.id;
          const previous = (await chrome.storage.session.get(key))[key] ?? [];
          await chrome.storage.session.set({ [key]: addPage(previous, page) });
          const data = format === 'csv' ? toCsv([page]) : toJson([page]);
          const mime = format === 'csv' ? 'text/csv' : 'application/json';
          const downloadId = await chrome.downloads.download({
            url: 'data:' + mime + ';charset=utf-8,' + encodeURIComponent(data),
            filename: fileName([page], format), saveAs: false,
          });
          const n = page.rows.length;
          await save({ ...job, status: 'done', downloadId, detail: 'Exported ' + n + (n === 1 ? ' sold result' : ' sold results') +
            ' from the first page. Check Chrome Downloads.' });
          return;
        }
      }
      await wait(600);
    }
    throw new Error(submitted
      ? 'The sold results did not finish loading. Check the Product Research tab or try the search again.'
      : 'The Product Research search form did not become ready. Check the eBay tab and try again.');
  } catch (error) {
    await save({ ...job, status: 'error', detail: error instanceof Error ? error.message : 'The search could not finish.' });
  } finally {
    running = false;
  }
}
