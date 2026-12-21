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

## Reproducing a miss without the live site

`ING eBay AutoLister.Tests/AppraisalOfflineHarness.cs` runs the real sold-comps repository, matcher and price estimator
(wired as `/api/snap` wires them) against any copy of `Marketplace.db`, opened read-only, and writes the comparables it
chose for each title and the price. It does nothing unless these are set:

```
ING_APPRAISAL_DB=C:\INGListing\Data\Marketplace.db
ING_APPRAISAL_TITLES=<text file, one "title" or "title|reference price" per line>
ING_APPRAISAL_OUT=<report file to write>
dotnet test "ING eBay AutoLister.Tests" --filter "FullyQualifiedName~AppraisalOfflineHarness"
```

It skips the live sold lookup and the AI fallback, so it shows what the stored comps alone answer. It does run the
category's valuation rule the way `/api/snap` does, so an item the comps price but the rule refuses shows as `none`
with the reason beside it.

## Causes found behind the first score (fixed on branch `appraisal/fix-1`, 2026-12-21)

- The stored-comps read had no ORDER BY: it kept the 500 oldest matching rows, never the newest, and never the rows a
  live lookup had just filed.
- One-character words and "pro" were dropped from the search and never checked afterwards, so the 6 in "Fenix 6 Pro"
  and the 2 in "Quest 2" were not part of the question.
- Joined names were split before searching ("AirPods" to "Air Pods", "KitchenAid" to "Kitchen Aid"), finding only the
  few listings spelt as two words.
- Parts and accessories carry every word of the product's name, outnumber it, and set the median.
- The word "case" alone excluded complete products ("AirPods Pro ... with MagSafe Charging Case").
- Rows with a price of 0 were counted as sales.

See `Services/TypedQuery.cs`, `Services/WholeUnitComps.cs` and `AppraisalWholeProductTests.cs`.

## Causes found behind the second score (84%, fixed on the same branch, 2026-12-21)

- The price came from the 20 newest matching sales. For anything that sells daily that is one or two days (an Xbox
  Series S was priced from twenty sales made on Black Friday). The lookup now also returns a price sample: accepted
  sales taken at an even stride down all the candidates, kept to the last 60 days when that leaves at least 20. The
  20 shown, and what feeds sell-through and liquidity, are unchanged.
- Sales of the item plus extras ("w/ 2 Controllers & Headset", "with 5 games") carry every word of the name. They are
  dropped from the price sample when they also sold for more than the plain ones.
- A word in the title that says the thing is absent ("Disc-Free", "No Disc Drive") counted as having it.
- Faulty and incomplete units ("BAD HDMI", "No SSD", "won't power on") counted as whole ones.
- Miners: "S19" matched "S19k Pro" and "S19 XP" by prefix, and a hashrate only counted when both titles stated one.
  A miner typed with a hashrate is now asked for by series, version and hashrate (`Services/MinerIdentity.cs`).
- A name with a real part number ("1756-L61") still demanded every other word of the name ("ControlLogix") in each
  comparable, which threw away most of that part's sales.
- Sizes: "5.5 qt" did not find "5 1/2 qt", "5.5-Quart" or "5.5Qt".
- "dutch oven" contains "oven", so it was filed under Appliances, whose rule refuses any row with no asking price.
  An appraisal never has one. Cookware and countertop items are no longer appliances, and an appraisal of something
  that is not a vehicle is no longer refused for having no ask.

See `AppraisalRound2Tests.cs`.
