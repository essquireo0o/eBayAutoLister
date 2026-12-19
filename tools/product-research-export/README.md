# ING Product Research Export

Chrome opens a minimized Product Research window for one sold search every 30 minutes while Chrome is running. It rotates the terms in Background research, closes the research window after each scan, and pauses after an eBay sign-in or verification screen. A successful manual search resumes collection. The existing CSV and JSON export controls still work.

On the owner's Windows PC, the ING Product Research Background Sync task starts research_bridge.py at sign-in without a console. The bridge listens on 127.0.0.1:9476 and only accepts the unpacked extension's exact Chrome origin. It forwards validated US sold research over the owner's existing SSH connection. The extension keeps its most recent pending snapshot per term and retries on the next check.

The shared ING Listing database stores snapshots in browser_research_snapshots under the owner's account. The importer also upserts queryable rows in browser_research_comps with item title, listing URL, average sold price, shipping, sold quantity, and last sold date. Each refresh replaces the previous rows for the same account and search. It does not modify individual sold-sale records or the valuation cache. SnapWorth uses the same hosted engine; its existing valuation does not currently consume these observations.

To update Chrome, reload ING Product Research Export from chrome://extensions. Open the extension to change the search terms, switch scheduling off, or see database sync status.
