# Live appraisal accuracy check

Owner, 2026-12-21: "The whole point of this app is to get appraisals ... it has to be right."
This is the measure of that. It is the owner's yardstick: do not tune the product to this item list, and do not
loosen it to raise the score.

## What it does

`check.py` runs on the hosted box. For each item in `items.json` it:

1. asks the live product what the item is worth: `POST https://app.inglisting.com/api/snap {"title": ...}`, the same call
   Snapraisal makes for a typed item name;
2. builds a reference from real sales of exactly that item in `/srv/ing-marketplace/Marketplace.db` over the last 120
   days: every `must` word in the title, one of `any`, none of `not`, and no broken, parts or untested rows;
3. marks the answer `ok` when it is within 25% of the reference median or inside the middle half of those sales,
   `miss` when it is further out, `gross` when it is off by more than half, `no-price` when the app returned none, and
   `no-reference` when fewer than 10 clean sales exist (not scored).

The reference is a strict title filter, not a hand-checked truth. A wide middle half (for example 24 to 350) means the
reference itself still mixes things and that item's verdict deserves less weight.

## Where things are

| What | Where |
|---|---|
| Script and items on the box | `/opt/ing-appraisal-check/` (copied from this folder) |
| Results | `/var/lib/ing-appraisal-check/latest.md`, `latest.json`, `history.jsonl` |
| Schedule | systemd timer `ing-appraisal-check.timer`, every 6 hours |
| Sign-in for the check account | `/etc/ing-listing-engine/appraisal-check.env` on the box, root only. Never copy it anywhere |
| Bot hook | `%LOCALAPPDATA%\ING\BackgroundBots\appraisal_focus.py` puts the score and worst items into the recursive bot's brief |

Run by hand: `ssh root@<box> 'cd /opt/ing-appraisal-check && python3 check.py'` (about 4 minutes), or pass item ids
to check a few. Each item costs one live sold-comps request.

## First score

2026-12-21: 25 of 42 right (60%), 10 off by more than half. Patterns seen in that run:

- accessories or parts priced as the whole item (AirPods Pro 2 at 19, Roomba i7 at 27, Vitamix 5200 at 22, Technics
  SL-1200MK2 at 207, Singer 221 at 24);
- the wrong, dearer variant matched (Fenix 6 Pro at 296, Quest 2 128GB at 225, Apple Watch 7 at 132, Latitude 5420 at 245);
- only 3 or 4 comparables used when the database holds hundreds (KitchenAid Artisan, PS5, Nikon D3500);
- no price at all for an item with 138 clean sales (Le Creuset 5.5 qt dutch oven);
- every one of these was returned from about 20 comparables, most with tier "low".
