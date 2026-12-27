import { fetchPlan, queueResearchPage, syncResearch } from './sync.mjs';
import { captureProductResearch } from './capture.mjs';
import { PRIORITY_TERMS, MINER_COUNT } from './mining-models.mjs';
import { addPage, fileName, toCsv, toJson } from './export.mjs';
import { JOB_KEY, JOB_TIMEOUT_MS, MAX_CAPTURE_PAGES, MAX_CAPTURE_ROWS, RESEARCH_URL, readRequest, sameKeyword, submitProductResearch } from './research.mjs';
import {
  IDLE_ALARM, IDLE_RESULTS, IDLE_SETTINGS, idleSettings, minerPriorityIndex, nextIdleSearch,
  rankIdleItems, sortProductResearchBySold, storeIdleScan, toIdleScan,
} from './idle.mjs';

let running = null;
// Human-like pacing between consecutive searches so eBay's research tool never sees a
// fixed, robotic cadence (which is what trips bot checks / CAPTCHAs). Each capture already
// takes ~10-20s of real page work; on top of that we add an IRREGULAR gap, and every
// ~20-33 searches a longer "stepped away" break. nextAllowedAt (stored in idle state) makes
// the 30s Chrome alarm respect the gap instead of jumping it. The sweep still chains itself
// through the whole PRIORITY_TERMS list in one pass, just at a varied, unhurried rhythm.
const rand = (lo, hi) => lo + Math.floor(Math.random() * (hi - lo + 1));
let sinceBreak = 0;
let breakEvery = rand(20, 33);
function nextChainDelay() {
  sinceBreak += 1;
  if (sinceBreak >= breakEvery) {
    sinceBreak = 0;
    breakEvery = rand(20, 33);
    return rand(45_000, 150_000); // occasional longer pause, 45s-2.5min
  }
  return rand(2_500, 11_000); // ordinary irregular gap, 2.5-11s
}
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
// 2026-12-20 the owner said "turn it off for now"; 2026-12-27 he turned it back on ("use my chrome
// scrapper for items - we need to build a giant database"). Set to true for a hard stop.
const SWEEP_OFF = false;
const SWEEP_OFF_DETAIL = 'Automatic research is turned off.';
// Quiet hours (owner's rule): the automatic sweep pauses from 9pm to 10am Eastern.
// Computed in America/New_York so it holds whatever time zone the machine is set to.
const QUIET_START_ET = 21; // 9pm ET
const QUIET_END_ET = 10;   // 10am ET
function etHour() {
  const parts = new Intl.DateTimeFormat('en-US', { timeZone: 'America/New_York', hour: 'numeric', hour12: false }).formatToParts(new Date());
  const h = Number(parts.find(p => p.type === 'hour')?.value);
  return Number.isFinite(h) ? (h === 24 ? 0 : h) : new Date().getHours();
}
function inQuietHours() {
  const h = etHour();
  return h >= QUIET_START_ET || h < QUIET_END_ET;
}
const saveJob = job => chrome.storage.session.set({ [JOB_KEY]: job });
const saveIdle = idle => chrome.storage.local.set({ [IDLE_RESULTS]: idle });

class ResearchAccessError extends Error {}
class ResearchCancelled extends Error {}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (message?.type !== 'start-research' || sender.id !== chrome.runtime.id ||
      sender.url !== chrome.runtime.getURL('popup.html')) return;
  if (running) {
    reply({ error: 'A Product Research search is already running. Try again in a moment.' });
    return;
  }
  try {
    const request = readRequest(message);
    const task = { kind: 'manual', cancelled: false };
    running = task;
    void runManual(task, request);
    reply({ ok: true });
  } catch (error) {
    reply({ error: error.message });
  }
});

chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === IDLE_ALARM) void checkIdle();
});
chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local' || !changes[IDLE_SETTINGS]) return;
  if (!idleSettings(changes[IDLE_SETTINGS].newValue).enabled && running?.kind === 'idle') running.cancelled = true;
  else void checkIdle();
});

async function ensureIdleAlarm() {
  const alarm = await chrome.alarms.get(IDLE_ALARM);
  if (!alarm || alarm.periodInMinutes !== 0.5) {
    await chrome.alarms.create(IDLE_ALARM, { delayInMinutes: 0.5, periodInMinutes: 0.5 });
  }
}
void ensureIdleAlarm().then(checkIdle);

function stopIfCancelled(task) {
  if (task.cancelled) throw new ResearchCancelled('Background research switched off.');
}

async function execute(tabId, func, args = []) {
  let tab;
  try { tab = await chrome.tabs.get(tabId); }
  catch { throw new Error('The Product Research tab was closed.'); }
  if (tab.status !== 'complete') return null;
  try {
    const [injection] = await chrome.scripting.executeScript({ target: { tabId }, func, args });
    return injection?.result ?? null;
  } catch {
    // The page can unload between tabs.get and injection when eBay submits the form.
    const latest = await chrome.tabs.get(tabId).catch(() => null);
    if (!latest) throw new Error('The Product Research tab was closed.');
    if (latest.status === 'loading') return null;
    throw new ResearchAccessError('Open the eBay tab and sign in or finish any verification it requests, then run a manual search.');
  }
}

async function soldPage(task, keyword, deadline, progress = async () => {}) {
  stopIfCancelled(task);
  let tab;
  if (task.kind === 'idle') {
    const window = await chrome.windows.create({ url: 'about:blank', state: 'minimized' });
    task.windowId = window.id;
    tab = window.tabs?.[0];
  } else tab = await chrome.tabs.create({ active: true });
  if (!Number.isInteger(tab?.id)) throw new Error('Chrome could not open Product Research.');
  task.tabId = tab.id;
  await progress('Waiting for the Product Research form…');
  stopIfCancelled(task);
  await chrome.tabs.update(tab.id, { url: RESEARCH_URL });
  let submitted = false;
  let sortClicks = 0;
  let sorted = false;
  let beforeSort;
  let sortDeadline = 0;
  while (Date.now() < deadline) {
    stopIfCancelled(task);
    if (!submitted) {
      const state = await execute(tab.id, submitProductResearch, [keyword]);
      if (state === 'blocked') throw new ResearchAccessError('eBay needs you to sign in or finish verification. Then run a manual search to resume idle research.');
      if (state === 'submitted') {
        submitted = true;
        await progress('Search submitted. Waiting for sold results…');
      }
    } else {
      const result = await execute(tab.id, captureProductResearch);
      stopIfCancelled(task);
      if (result?.state === 'empty') return beforeSort ?? null;
      if (result?.state === 'wrong-page' || result?.state === 'blocked') {
        throw new ResearchAccessError('eBay left Product Research. Check the eBay tab, then run a manual search.');
      }
      if (beforeSort && Date.now() >= sortDeadline) return beforeSort;
      if (result?.page?.rows?.length && sameKeyword(result.page.keyword, keyword)) {
        if (task.kind === 'idle' && !sorted) {
          const state = await execute(tab.id, sortProductResearchBySold, [sortClicks]);
          if (state === 'clicked') {
            beforeSort ??= { ...result.page, resultType: result.page.resultType || 'SOLD', siteSorted: false };
            sortDeadline = Date.now() + 7000;
            sortClicks++;
            await wait(900);
            continue;
          }
          if (state === 'sorted' && sortClicks > 0) {
            sorted = true;
            // Read a fresh copy once the sort indicator has changed.
            await wait(350);
            continue;
          }
          sorted = state === 'sorted';
        }
        return { ...result.page, resultType: result.page.resultType || 'SOLD', siteSorted: sorted };
      }
    }
    await wait(600);
  }
  throw new Error(submitted
    ? 'The sold results did not finish loading. Try the search again.'
    : 'The Product Research search form did not become ready.');
}

async function soldCapture(task, keyword, deadline, progress = async () => {}, maxPages = MAX_CAPTURE_PAGES) {
  let page = await soldPage(task, keyword, deadline, progress);
  if (!page) return null;

  const first = page;
  const rows = new Map();
  const rowKey = row => row.listingUrl || JSON.stringify([row.title, row.values]);
  const signature = value => JSON.stringify(value.rows.map(rowKey));
  let pages = 0;

  while (pages < maxPages) {
    for (const row of page.rows) {
      if (!rows.has(rowKey(row))) rows.set(rowKey(row), row);
      if (rows.size >= MAX_CAPTURE_ROWS) break;
    }
    pages++;
    if (rows.size >= MAX_CAPTURE_ROWS || pages === maxPages || Date.now() >= deadline) break;
    stopIfCancelled(task);
    const previousSignature = signature(page);
    const previousNumber = Number.parseInt(page.pageNumber, 10);
    const step = await execute(task.tabId, captureProductResearch, [true]);
    if (step?.state === 'blocked' || step?.state === 'wrong-page') {
      throw new ResearchAccessError('eBay needs you to sign in or finish verification. Then run a manual search to resume idle research.');
    }
    if (step?.state !== 'advanced') break;
    await progress('Captured ' + rows.size + ' sold results. Waiting for the next page…');

    const pageDeadline = Math.min(deadline, Date.now() + 10_000);
    let next;
    while (Date.now() < pageDeadline) {
      await wait(600);
      stopIfCancelled(task);
      const result = await execute(task.tabId, captureProductResearch);
      if (result?.state === 'blocked' || result?.state === 'wrong-page') {
        throw new ResearchAccessError('eBay needs you to sign in or finish verification. Then run a manual search to resume idle research.');
      }
      if (result?.state === 'empty') break;
      const candidate = result?.page;
      if (!candidate?.rows.length || !sameKeyword(candidate.keyword, keyword)) continue;
      const candidateNumber = Number.parseInt(candidate.pageNumber, 10);
      if (Number.isFinite(previousNumber) && Number.isFinite(candidateNumber) && candidateNumber <= previousNumber) continue;
      if (signature(candidate) === previousSignature || !candidate.rows.some(row => !rows.has(rowKey(row)))) continue;
      if (JSON.stringify(candidate.columns) !== JSON.stringify(first.columns)) break;
      next = candidate;
      break;
    }
    if (!next) break;
    page = next;
  }
  return {
    ...first,
    capturedAt: page.capturedAt,
    pageNumber: pages > 1 ? (first.pageNumber || '1') + '–' + (page.pageNumber || pages) : first.pageNumber,
    rows: [...rows.values()],
  };
}

// Records the miner catalog position, and when a pass over it finished.
function minerProgress(state, nextIndex) {
  if (nextIndex === undefined) return { minerPriorityIndex: state.minerPriorityIndex };
  return nextIndex >= PRIORITY_TERMS.length
    ? { minerPriorityIndex: nextIndex, minerPassDoneAt: Date.now() }
    : { minerPriorityIndex: nextIndex };
}

async function resumeIdleAfterManualSearch() {
  const state = (await chrome.storage.local.get(IDLE_RESULTS))[IDLE_RESULTS];
  if (state?.requiresSignIn) {
    await saveIdle({ ...state, requiresSignIn: false, detail: 'eBay research is connected. Waiting for the next background search.' });
  }
}

async function runManual(task, { keyword, format }) {
  const deadline = Date.now() + JOB_TIMEOUT_MS;
  let job = { status: 'running', keyword, format, deadline, detail: 'Opening eBay Product Research…' };
  try {
    await saveJob(job);
    const page = await soldCapture(task, keyword, deadline, async detail => {
      job = { ...job, tabId: task.tabId, detail };
      await saveJob(job);
    });
    await resumeIdleAfterManualSearch();
    if (page) await queueResearchPage(page);
    if (!page) {
      await saveJob({ ...job, status: 'done', detail: 'eBay returned no sold results for ' + keyword + '.' });
      return;
    }
    const key = 'research-tab-' + task.tabId;
    const previous = (await chrome.storage.session.get(key))[key] ?? [];
    await chrome.storage.session.set({ [key]: addPage(previous, page) });
    const data = format === 'csv' ? toCsv([page]) : toJson([page]);
    const mime = format === 'csv' ? 'text/csv' : 'application/json';
    const downloadId = await chrome.downloads.download({
      url: 'data:' + mime + ';charset=utf-8,' + encodeURIComponent(data),
      filename: fileName([page], format), saveAs: false,
    });
    await syncResearch();
    const n = page.rows.length;
    await saveJob({ ...job, status: 'done', downloadId, detail: 'Exported ' + n + (n === 1 ? ' sold result' : ' sold results') +
      '. Check Chrome Downloads.' });
  } catch (error) {
    await saveJob({ ...job, status: 'error', detail: error instanceof Error ? error.message : 'The search could not finish.' });
  } finally {
    running = null;
  }
}

async function checkIdle() {
  if (running) return;
  if (SWEEP_OFF) {
    const stored = await chrome.storage.local.get(IDLE_RESULTS);
    const state = stored[IDLE_RESULTS] ?? {};
    if (state.detail !== SWEEP_OFF_DETAIL) await saveIdle({ ...state, detail: SWEEP_OFF_DETAIL });
    return;
  }
  // Hold the automatic sweep during quiet hours; the 30s alarm resumes it after 10am ET.
  if (inQuietHours()) {
    const stored = await chrome.storage.local.get(IDLE_RESULTS);
    const state = stored[IDLE_RESULTS] ?? {};
    if (state.detail !== 'Paused 9pm–10am ET. Resuming automatically this morning.') {
      await saveIdle({ ...state, detail: 'Paused 9pm–10am ET. Resuming automatically this morning.' });
    }
    return;
  }
  const task = { kind: 'idle', cancelled: false };
  running = task;
  let state;
  let term;
  let nextMinerIndex;
  let planNext;
  let chain = false;
  try {
    await syncResearch();
    const stored = await chrome.storage.local.get([IDLE_SETTINGS, IDLE_RESULTS]);
    const settings = idleSettings(stored[IDLE_SETTINGS]);
    state = stored[IDLE_RESULTS] ?? {};
    if (task.cancelled) return;
    term = nextIdleSearch(settings, state);
    if (!term) return;
    // Claude's plan first (a new plan restarts at its top), then the fixed lists.
    const plan = await fetchPlan();
    if (plan && plan.updated !== state.planUpdated) state = { ...state, planUpdated: plan.updated, planIndex: 0 };
    const planIndex = Number.isInteger(state.planIndex) ? state.planIndex : 0;
    const planTerm = plan && planIndex < plan.terms.length ? plan.terms[planIndex] : null;
    if (planTerm) { term = planTerm; planNext = planIndex + 1; }
    const minerIndex = minerPriorityIndex(state);
    const inPriority = !planTerm && minerIndex < PRIORITY_TERMS.length;
    if (inPriority) nextMinerIndex = minerIndex + 1;
    const detail = planTerm ? 'Claude plan ' + planNext + ' of ' + plan.terms.length + ' · ' + term : !inPriority
      ? 'Checking sold listings for ' + term + '…'
      : minerIndex < MINER_COUNT
        ? 'Checking miner ' + (minerIndex + 1) + ' of ' + MINER_COUNT + ' · ' + term
        : 'Checking item ' + (minerIndex - MINER_COUNT + 1) + ' of ' +
          (PRIORITY_TERMS.length - MINER_COUNT) + ' · ' + term;
    state = { ...state, attemptedAt: Date.now(), lastTerm: term, detail };
    await saveIdle(state);
    // One page per term: eBay sorts by units sold, so page 1 is the strongest price signal.
    // Chain straight to the next term so the whole priority list is swept in a single pass.
    chain = planTerm ? true : inPriority && nextMinerIndex < PRIORITY_TERMS.length;
    const page = await soldCapture(task, term, Date.now() + JOB_TIMEOUT_MS, async () => {}, 1);
    stopIfCancelled(task);
    if (page) { await queueResearchPage(page); await syncResearch(); }
    const scan = toIdleScan(term, page);
    const scans = storeIdleScan(state.scans, scan, settings);
    const n = scan.items.length;
    await saveIdle({ ...state, ...minerProgress(state, nextMinerIndex), ...(planNext ? { planIndex: planNext } : {}), scans, detail: n
      ? 'Ranked ' + n + ' results for ' + term + '.'
      : 'eBay returned no results with a sold quantity for ' + term + '.' });
    const ranked = rankIdleItems(scans, settings);
    await chrome.action.setBadgeBackgroundColor({ color: '#23766c' });
    await chrome.action.setBadgeText({ text: ranked.length ? 'TOP' : '' });
  } catch (error) {
    if (term && state) {
      const wasCancelled = error instanceof ResearchCancelled;
      const requiresSignIn = error instanceof ResearchAccessError;
      const advance = !wasCancelled && !requiresSignIn && nextMinerIndex !== undefined;
      const advancePlan = !wasCancelled && !requiresSignIn && planNext !== undefined;
      chain = advancePlan || (advance && nextMinerIndex < PRIORITY_TERMS.length);
      await saveIdle({ ...state, ...minerProgress(state, advance ? nextMinerIndex : undefined),
        ...(advancePlan ? { planIndex: planNext } : {}),
        requiresSignIn, detail: wasCancelled
        ? 'Background research paused.'
        : error instanceof Error ? error.message : 'The idle search could not finish.' });
    }
  } finally {
    if (task.windowId) await chrome.windows.remove(task.windowId).catch(() => {});
    else if (task.tabId) await chrome.tabs.remove(task.tabId).catch(() => {});
    running = null;
    if (chain && !task.cancelled) {
      const delay = nextChainDelay();
      // Persist when the next search may start, so an intervening 30s alarm honours the gap.
      const stored = await chrome.storage.local.get(IDLE_RESULTS);
      await saveIdle({ ...(stored[IDLE_RESULTS] || {}), nextAllowedAt: Date.now() + delay });
      setTimeout(() => { void checkIdle(); }, delay);
    }
  }
}
