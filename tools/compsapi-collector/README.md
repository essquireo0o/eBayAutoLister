# ING CompsAPI broad sold-price collector

Collects sold listings from CompsAPI into the **new server**, `/srv/ing-marketplace/Marketplace.db`. The target is 75,000,000 unique `SoldListings.ItemId` records, including the existing database. Raw provider pages are gzip archived in append-only `CompsApiPages`. Duplicate listings never inflate the target count. Cancelled/incomplete sales and invalid prices stay in the raw archive but do not become pricing comps.

Three network workers run in one supervised service. All database writes are serialized. Source fields are mapped to the existing application schema; its full-text triggers remain intact. No app/container/Chrome-extension settings are changed.

## Owner's limits

- Maximum 80% of the **account-wide** monthly quota; other searches count toward that ceiling too. At the verified Business quota of 300,000 requests this is 240,000, reserving 60,000. The provider's free usage endpoint is polled during collection. In-flight accounting conservatively reserves calls; simultaneous external calls between polls cannot be centrally controlled by this worker.
- All HTTP requests, including quota checks, share a maximum 96 requests/minute (80% of the verified 120/minute limit). A lower provider limit automatically lowers the worker limit.
- No purchases, auto-upgrades, quota top-ups or plan changes.
- Pause below a 12 GiB free-disk reserve. Resume after capacity is restored.

## Coverage and recovery

`seeds.json` spans antiques, coins, collectibles, jewelry, watches, electronics, networking, mining hardware, tools, industrial equipment, laboratory gear, cameras, audio, instruments, games, toys, cards, comics, books, media, kitchenware, furniture, art, clothing, sports, auto parts and hobbies. Initial jobs cover the latest 30-day fixed windows, across used/new/open-box/refurbished/parts conditions. Pagination completes each window, then queues older monthly windows down to the provider's three-year boundary. Page-limit windows split into smaller date ranges. Saturated single days are explicitly marked `capped` rather than falsely recorded as complete. This is one finite backfill; completed categories are not automatically re-seeded on later days. This is broad collection, not a claim of complete marketplace coverage.

Every received page is durably journaled before import. A database interruption replays that page without making a new paid call. Cross-database restarts may replay an import; the unique item index prevents duplicate prices. A paused pagination walk older than 3.5 hours restarts safely at page one and deduplicates already saved records.

## Operations

- Code: `/opt/ing-compsapi/`
- Queue/counters/journal: `/srv/ing-compsapi/collector.db`
- Status: `/srv/ing-compsapi/status.json`
- Unit: `ing-compsapi-collector.service`
- Logs: `journalctl -u ing-compsapi-collector.service`
- Pause/resume: `systemctl stop ing-compsapi-collector` / `systemctl start ing-compsapi-collector`

The API credential is provided through **systemd encrypted credentials**; it is not in the repository, unit command line, environment file, database, or logs. The Windows copy remains account-encrypted in the owner's vault directory. Never publish raw API pages as a competing feed; the provider permits indefinite internal retention and derived pricing views.

No automated deletion or expiration of imported sold records/raw pages is configured. Permanent retention still depends on keeping server storage and backups; increasing the record target may require more disk. The collector reports a disk pause rather than filling the server. Existing database backups should include `Marketplace.db` and the collector state using a consistent SQLite backup/snapshot.

Source/API contract: https://compsapi.com/docs

## Finite miner-first backfill

Owner correction: there is NO permanent percentage allocation to miners. Available unfinished mining jobs run first, including pagination and older history windows. When those are exhausted, workers move on to unfinished non-mining categories with broad rotation. Jobs waiting for a retry do not block other eligible work. A completed category is never automatically re-seeded the following day. Existing data and checkpoints are preserved. API-limited/rejected/expired windows are reported as gaps rather than falsely called complete (`mining_backfill_state`). The 20% account quota reservation and server destination are unchanged. Twelve tests cover completion handoff, no repeat seeding, quota, deduplication and recovery.
