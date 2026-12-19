const fields = [
  ['Captured at (UTC)', 'capturedAt'], ['Keyword', 'keyword'], ['Marketplace', 'marketplace'],
  ['Result type', 'resultType'], ['Page', 'pageNumber'], ['Research URL', 'sourceUrl'],
];

export function addPage(batch, page) {
  const signature = entry => JSON.stringify([
    entry.sourceUrl, entry.keyword, entry.resultType, entry.pageNumber, entry.columns, entry.rows,
  ]);
  if (batch.some(previous => signature(previous) === signature(page))) return batch;
  return [...batch, page];
}

export function countRows(batch) {
  return batch.reduce((count, page) => count + page.rows.length, 0);
}

function csvCell(value) {
  const cell = String(value ?? '');
  // Item titles and other page text can begin with spreadsheet formulas.
  const formula = /^[\s\u0000-\u001F]*[=+\-@]/u.test(cell) && !/^-\d+(?:\.\d+)?%?$/.test(cell);
  const safe = formula ? "'" + cell : cell;
  return '"' + safe.replaceAll('"', '""') + '"';
}

export function csvRows(records) {
  return '\uFEFF' + records.map(row => row.map(csvCell).join(',')).join('\r\n') + '\r\n';
}

export function toCsv(batch) {
  const displayed = [...new Set(batch.flatMap(page => page.columns))];
  const headings = [...fields.map(([label]) => label), 'eBay item URL', 'Item title', ...displayed.map(label => 'Result: ' + label)];
  const records = [headings];
  for (const page of batch) {
    const indexes = new Map(page.columns.map((label, i) => [label, i]));
    for (const row of page.rows) {
      records.push([...fields.map(([, key]) => page[key]), row.listingUrl, row.title, ...displayed.map(label => row.values[indexes.get(label)] ?? '')]);
    }
  }
  return csvRows(records);
}

export function toJson(batch) {
  return JSON.stringify({ format: 'ing-product-research', version: 1, rowCount: countRows(batch), pages: batch }, null, 2) + '\n';
}

export function fileName(batch, extension) {
  const keywords = new Set(batch.map(page => page.keyword).filter(Boolean));
  const keyword = keywords.size === 1 ? [...keywords][0] : 'results';
  const slug = keyword.normalize('NFKD').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 55);
  return 'ebay-product-research-' + (slug || 'results') + '-' + new Date().toISOString().slice(0, 10) + '.' + extension;
}
