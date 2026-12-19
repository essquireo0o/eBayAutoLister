// This function is injected into the active tab's isolated world. Keep it self-contained.
export function captureProductResearch(advance = false) {
  const here = new URL(location.href);
  const marketplaces = ['com', 'ca', 'co.uk', 'com.au', 'de', 'fr', 'it', 'es', 'at', 'be', 'ch', 'ie', 'nl', 'pl'];
  const ebay = url => url.protocol === 'https:' &&
    marketplaces.some(tld => url.hostname === 'ebay.' + tld || url.hostname.endsWith('.ebay.' + tld));
  if (!ebay(here) || !/^\/sh\/research(?:\/|$)/i.test(here.pathname)) {
    return { state: 'wrong-page', error: 'Open Seller Hub → Research → Product Research in this tab first.' };
  }

  const clean = value => (value || '').replace(/\s+/g, ' ').trim();
  const text = element => clean(element?.innerText);
  const visible = element => !!element?.getClientRects().length &&
    !element.closest('[hidden], [aria-hidden="true"]') && getComputedStyle(element).visibility === 'visible';
  const main = document.querySelector('main, [role="main"], #mainContent') || document.body;
  const challenge = [...document.querySelectorAll('input[type="password"], iframe[title*="captcha" i], h1, h2')]
    .filter(visible).some(element => element.matches('input, iframe') ||
      /^(security (check|measure)|verify (your identity|you are human)|access denied|sign in to ebay)\b/i.test(element.innerText.trim()));
  if (challenge) return { state: 'blocked', error: 'Finish signing in or verifying your account in eBay first.' };
  if ([...main.querySelectorAll('[aria-busy="true"], [role="progressbar"]')].some(visible)) {
    return { state: 'loading', error: 'Product Research is still loading.' };
  }
  if (advance) {
    const controls = [...main.querySelectorAll('button, a[href], [role="button"]')].filter(visible);
    const regions = 'nav, [role="navigation"], [class*="pagination" i], [data-testid*="pagination" i]';
    const next = controls.find(element => {
      const label = clean(element.getAttribute('aria-label') || element.getAttribute('title') || text(element));
      return element.relList?.contains('next') ||
        /^next page(?:\s*[,:(]\s*\d+\)?)?$/i.test(label) ||
        (/^next$/i.test(label) && element.closest(regions));
    });
    if (!next || next.disabled || next.getAttribute('aria-disabled') === 'true') return { state: 'end' };
    next.click();
    return { state: 'advanced' };
  }
  const itemLink = element => {
    for (const link of element.querySelectorAll('a[href]')) {
      if (!visible(link)) continue;
      const url = new URL(link.href, here);
      if (!ebay(url) || !/^\/itm\/(?:[^/]+\/)?[0-9]+(?:\/|$)/i.test(url.pathname)) continue;
      const id = url.pathname.split('/').filter(Boolean).at(-1);
      if (/^\d+$/.test(id)) return { url: url.origin + '/itm/' + id, title: text(link) };
    }
    return { url: '', title: '' };
  };

  const columnNames = raw => {
    const names = new Set();
    return raw.map((value, index) => {
      const base = value || 'Column ' + (index + 1);
      let name = base;
      for (let repeat = 2; names.has(name); repeat++) name = base + ' (' + repeat + ')';
      names.add(name);
      return name;
    });
  };

  const candidates = [];
  for (const table of main.querySelectorAll('table, [role="table"], [role="grid"]')) {
    if (!visible(table)) continue;
    const rows = [...table.querySelectorAll('tr, [role="row"]')]
      .filter(row => visible(row) && row.closest('table, [role="table"], [role="grid"]') === table);
    const head = rows.find(row => row.querySelector('th, [role="columnheader"]'));
    if (!head) continue;
    const cellsFor = row => [...row.querySelectorAll(
      ':scope > th, :scope > td, :scope > [role="columnheader"], :scope > [role="cell"], :scope > [role="gridcell"], :scope > [role="rowheader"]'
    )].filter(visible);
    const raw = cellsFor(head).map(text);
    const columns = columnNames(raw);
    const titleColumn = raw.findIndex(label => /\b(item|listing|title|product)\b/i.test(label));
    const display = raw.join(' ').toLowerCase();
    const marketHeadings = /\b(price|sold|shipping|listed|sell-through|bids|watchers)\b/i.test(display);
    if (!marketHeadings || columns.length < 2) continue;
    const records = [];
    for (const row of rows) {
      if (row === head || row.querySelector('th[scope="col"], [role="columnheader"]')) continue;
      const cells = cellsFor(row).map(text);
      if (cells.length < 2 || !cells.some(Boolean)) continue;
      const listing = itemLink(row);
      const hasMarketValue = cells.some(value => /(?:[$£€¥]|\b(?:USD|CAD|AUD|GBP|EUR)\b)\s*\d|\d\s*%/i.test(value));
      if (!listing.url && !hasMarketValue) continue;
      const title = cells[titleColumn] || listing.title || cells[0];
      records.push({ title, listingUrl: listing.url, values: columns.map((_, index) => cells[index] || '') });
    }
    if (records.length) {
      const identified = records.filter(row => row.listingUrl).length;
      const titled = titleColumn >= 0;
      const saleSpecific = /\b(sold|sell-through|shipping)\b/i.test(display);
      if (identified || (titled && saleSpecific)) candidates.push({ columns, records, rank: identified > 0 ? 2 : 1 });
    }
  }

  // Some research layouts render result cards instead of a semantic table.
  if (!candidates.length) {
    const visited = new Set();
    const cards = [];
    for (const link of main.querySelectorAll('a[href*="/itm/"]')) {
      if (!visible(link)) continue;
      const card = link.closest('article, li, [data-testid*="result-item"], [data-testid*="listing-card"]');
      if (!card || visited.has(card)) continue;
      visited.add(card);
      const listing = itemLink(card);
      const details = (card.innerText || '').split(/\n+/).map(clean).filter(Boolean);
      if (!listing.url || !details.some(line => /[$£€¥]\s*\d|\b(?:USD|CAD|AUD|GBP|EUR)\s*\d/i.test(line))) continue;
      const title = listing.title || details[0];
      const other = details.filter(line => line !== title);
      cards.push({ title, listingUrl: listing.url, values: [title, other.join('\n')] });
    }
    if (cards.length) candidates.push({ columns: ['Item title', 'Displayed details'], records: cards, rank: 0 });
  }

  candidates.sort((a, b) => b.rank - a.rank || b.records.length - a.records.length);
  const selected = candidates[0];
  if (!selected) {
    if (/\b(no results found|no listings match|no data available|couldn.t find any results)\b/i.test(text(main))) {
      return { state: 'empty', error: 'eBay shows no results for this search. Try changing the filters.' };
    }
    return { error: 'No readable result rows. Run a Product Research search and wait for the listings to appear.' };
  }

  const safeParams = new Set(['keywords', 'marketplace', 'tabName', 'dayRange', 'startDate', 'endDate', 'categoryId',
    'conditionId', 'listingType', 'fromDate', 'toDate', 'page', 'pageNumber', 'limit', 'minPrice', 'maxPrice', 'offset']);
  const confirmed = new URL(here.origin + here.pathname);
  for (const [key, value] of here.searchParams) {
    if (safeParams.has(key)) confirmed.searchParams.append(key, value.slice(0, 400));
  }
  confirmed.searchParams.sort();
  const search = [...main.querySelectorAll('input[placeholder*="Enter keywords" i], input[placeholder*="MPN" i], input[name="keywords"], input[aria-label*="keyword" i], input[type="search"]')].find(visible);
  const currentPage = [...main.querySelectorAll('[aria-current="page"]')].find(visible);
  const stats = {};
  const names = [
    'avg sold price', 'average sold price', 'sold price range', 'avg shipping', 'average shipping',
    'total sold', 'sell-through', 'sell-through rate', 'total sellers', 'number of sellers',
  ].sort((a, b) => b.length - a.length);
  const lines = (main.innerText || '').split(/\n+/).map(clean).filter(Boolean);
  for (const [index, line] of lines.entries()) {
    const lower = line.toLowerCase();
    const label = names.find(name => lower === name || lower.startsWith(name + ':') || lower.startsWith(name + ' '));
    if (!label || stats[label]) continue;
    const value = clean(line.slice(label.length).replace(/^[:\s]+/, '')) || lines[index + 1];
    if (value && value.length <= 72 && /\d/.test(value)) stats[label] = value;
  }

  return {
    page: {
      capturedAt: new Date().toISOString(),
      sourceUrl: confirmed.href,
      keyword: clean(search?.value || here.searchParams.get('keywords')).slice(0, 400),
      marketplace: here.searchParams.get('marketplace') || here.hostname,
      resultType: here.searchParams.get('tabName') || '',
      pageNumber: text(currentPage) || here.searchParams.get('page') || here.searchParams.get('pageNumber') || '',
      stats,
      columns: selected.columns,
      rows: selected.records,
    },
  };
}
