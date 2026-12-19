# ING Product Research Export

A local Chrome extension for eBay Product Research, formerly Terapeak. Enter an item in the extension, and it opens the Sold search on eBay, fills the Research form, and downloads the first page of results as CSV or JSON.

## Install or update

1. Extract the ZIP. In Chrome, open **chrome://extensions** and turn on **Developer mode**.
2. Choose **Load unpacked** and select the folder containing **manifest.json**. If that folder is already installed and its files have been updated, click **Reload** on the extension card.
3. Optionally pin **ING Product Research Export** from the Chrome Extensions menu.

## Run a sold search

1. Sign in to eBay in Chrome as usual.
2. Open the extension from any tab, enter a product name, model, UPC, or search phrase, and choose CSV or JSON.
3. Click **Search sold results and download**. The extension opens [eBay Product Research](https://www.ebay.com/sh/research) and starts the Sold search. Look in Chrome Downloads for the result. If eBay asks you to sign in or verify your account, finish on eBay and rerun the search.

For additional pages, move to the next page in eBay and use **Capture more pages manually**. The batch includes the first automatically captured page. Capturing an identical page skips it. Download the full batch before restarting Chrome.

CSV columns preserve the displayed headings. JSON also includes per-page search context and visible summary figures. A grouped row can represent more than one sale. The extension works in the signed-in Chrome tab using eBay's visible form and results.
