const KEY = 'browser-research-sync-queue';
const STATUS = 'browser-research-sync-status';
const ENDPOINT = 'http://127.0.0.1:9476/v1/research';

export async function queueResearchPage(page) {
  if (!page || page.resultType !== 'SOLD') return;
  const { [KEY]: pending = {} } = await chrome.storage.local.get(KEY);
  const id = page.keyword.trim().toLowerCase();
  pending[id] = page;
  const recent = Object.entries(pending).sort((a,b) => b[1].capturedAt.localeCompare(a[1].capturedAt)).slice(0,20);
  await chrome.storage.local.set({ [KEY]: Object.fromEntries(recent) });
}

export async function syncResearch() {
  const { [KEY]: pending = {} } = await chrome.storage.local.get(KEY);
  for (const [id,page] of Object.entries(pending)) {
    try {
      const response = await fetch(ENDPOINT, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(page),
        signal: AbortSignal.timeout(35000),
      });
      const result = await response.json();
      if (!response.ok || !result.ok) {
        if (response.status !== 422 && response.status !== 413) throw new Error();
        delete pending[id];
        await chrome.storage.local.set({[KEY]:pending,[STATUS]:'Database sync skipped a result with unsupported fields.'});
        continue;
      }
      delete pending[id];
      await chrome.storage.local.set({ [KEY]: pending, [STATUS]: 'Synced ' + result.rows + ' rows to Marketplace.db on this PC.' });
    } catch {
      await chrome.storage.local.set({ [STATUS]: 'Database sync waiting for the Windows connection.' });
      return;
    }
  }
}
