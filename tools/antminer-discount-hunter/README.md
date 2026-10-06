# Antminer discount hunter → Telegram

Searches eBay for Antminer listings, prices each against **cleaned** sold comps, and
Telegram-pings you when a listing is well below the sold-comp median — with the link.

```
python hunter.py --dry-run         # find + print, send nothing
python hunter.py --probe "s19k pro"  # show the cleaned comp median for one model
python hunter.py                    # live: send Telegram alerts (deduped, capped)
python hunter.py --max 1            # live, but send at most 1 this run
```

## Why the comps need cleaning (the hard part)
`comps.php` keyword search is loose: a raw query for "antminer s19j pro" returns
~127k rows averaging $513 — fans, control boards, a $2.4M outlier — and relevance
order hands back accessories first. So the hunter pulls up to 500 rows and keeps only
**real units of the exact model**: same model (most-specific match wins), no
accessories (`fan|board|psu|cable|box|…` / "for antminer"), no for-parts/broken,
lots normalized to per-unit, price floor $300, sold within `COMP_DAYS`. Median of
what's left is the comp. Probe output shows the kept rows so you can sanity-check it.

## Tuning (top of hunter.py)
- `DISCOUNT_PCT` (15) — how far below comp median before it alerts.
- `MIN_COMPS` (3) — minimum clean comps required, or it stays silent (no guessing).
- `COMP_DAYS` (120) — recency window. Shorter = fewer false "discounts" when the
  market is falling. **This is the main knob if you get noise:** stale comps make a
  dropping market look like wall-to-wall discounts.
- `PRICE_FLOOR` (300) — below this = accessory/junk, ignored.
- `MAX_PER_RUN` (8) — cap so a market-wide dip can't flood Telegram.
- `MODELS` / `queries` — which models to hunt.

## Credentials it reuses (nothing new stored)
- eBay Browse API: client id/secret from `%LOCALAPPDATA%\ING AutoLister\credentials.json`.
- Sold comps: `https://inglisting.com/comps-api/comps.php` (key in web-credentials).
- Telegram: the already-paired bot in `%LOCALAPPDATA%\ING AutoLister\antminer-watch\telegram.dpapi`.
- Dedupe state: `…\antminer-watch\discount-hunter-seen.json`.

## Run it on a loop
Simplest: Task Scheduler every 15 min, or a `while` loop:
```powershell
while ($true) { python hunter.py; Start-Sleep -Seconds 900 }
```
Dedupe means re-runs only alert on listings you haven't been pinged about yet.
