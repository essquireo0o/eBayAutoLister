# ING Product Research Export

Chrome runs one sold search every 30 minutes in a minimized window while Chrome is running. Edit search terms and review sync status in the extension. A successful manual search after signing in to eBay resumes background collection.

The Windows task ING Product Research Background Sync runs at sign-in without a console. The bridge listens on 127.0.0.1:9476 and accepts requests from the installed extension origin. It writes directly to C:\INGListing\Data\Marketplace.db on the PC. The extension retains pending snapshots for retry when the bridge is unavailable.

The database keeps the original page context in browser_research_snapshots and queryable rows in browser_research_comps. Each accepted refresh updates its keyword and marketplace. The sold counts and prices preserve eBay's displayed grouped data. Existing SoldListings data is separate.
