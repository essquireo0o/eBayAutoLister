# ING Product Research Export

A local Chrome extension for exporting the sold or active results displayed by eBay Product Research, formerly Terapeak. The CSV uses the displayed table headings. The JSON also includes per-page search context and summary figures when the page displays them.

## Install

1. Extract the ZIP if you downloaded it.
2. In Chrome, open **chrome://extensions** and turn on **Developer mode**.
3. Choose **Load unpacked** and select the folder containing **manifest.json**.
4. Open the Extensions menu in Chrome and pin **ING Product Research Export** if you want it on the toolbar.

## Export your results

1. In your signed-in Chrome tab, open [eBay Product Research](https://www.ebay.com/sh/research), set your filters, and run a search.
2. Open the extension and choose **Capture this page**. For a multi-page export, go to the next page in the same tab and repeat. Recapturing an identical page skips it.
3. Choose **Download CSV** for Excel or **Download JSON** for a structured export. Save the files before restarting Chrome.

The extension reads the displayed page only after a capture. It keeps the batch in Chrome's current-session storage. It sends no network requests and leaves the signed-in session under Chrome's control. If a layout uses cards, the displayed details go in a single column. Sold quantities, prices, and dates retain the labels eBay displayed, so a grouped result can represent multiple sales.
