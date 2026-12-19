# ING Product Research Export

Chrome rotates through sold searches in a minimized window while Chrome is running. Each automatic search captures up to three results pages and syncs up to 150 unique rows. Each 30-second alarm can start the next search if the previous task has finished. Edit search terms and review sync status in the extension. A successful manual search after signing in to eBay resumes background collection.

The Windows task ING Product Research Background Sync runs at sign-in without a console. The bridge listens on 127.0.0.1:9476 and accepts requests from the installed extension origin. The Windows task passes `--remote-host` to write to the shared Marketplace.db through SSH. Running the bridge without that option uses `C:\INGListing\Data\Marketplace.db` on the PC. The extension retains pending snapshots for retry when the bridge is unavailable.

The database keeps the original page context in browser_research_snapshots and queryable rows in browser_research_comps. Each accepted refresh updates its keyword and marketplace. The sold counts and prices preserve eBay's displayed grouped data. Existing SoldListings data is separate.

High-demand listings require at least 10 reported units sold in the displayed search window and a last sale within 30 days. Antique activity counts distinct recent sold listings within each checked search. The schedule includes sterling silver flatware, pocket watches, transferware, brass candlesticks, cast iron skillets, and fountain pens by default. Full captured rows continue to be stored in the shared Marketplace database when the remote bridge is configured.
