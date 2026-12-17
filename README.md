# AI eBay Listing Software - Bulk eBay Lister for Windows | ING Listing Engine

> **ING Listing Engine** (ING eBay AutoLister) is **eBay listing software for Windows** that uses AI to write your listings, fill your item specifics, research sold prices and publish straight to eBay. Website: **[inglisting.com](https://inglisting.com)** | Hosted web app: **[app.inglisting.com](https://app.inglisting.com)** | Publisher: [ING Mining LLC](https://ingmining.com)

**ING Listing Engine is an AI eBay lister and bulk eBay listing tool.** Type a product name, paste a supplier or product URL, drop in a photo, or import an entire catalog page, and the **eBay auto lister** reads it with Claude AI and fills in your title, subtitle, category, **eBay item specifics**, condition, HTML description, price, shipping package and photos. It is built around **eBay listing automation** from end to end: an **AI product description generator**, an **eBay item specifics autofill** with a pre-publish readiness score, a built-in **eBay background remover** and photo editor, **eBay price research with sold comps** (a practical **Terapeak alternative** for day-to-day pricing), a deal radar and under-market auction finder (an **eBay sniper**-style research tool), **eBay inventory management** boards, profit, tax and store-plan reports, and **cross-listing** export for Facebook Marketplace, Mercari and Amazon. If you are looking for **eBay seller tools** that save hours per week, this is the whole workflow in one Windows app.

[![ING Listing Engine dashboard: AI eBay listing software with active listings, inventory quantity, catalog value and one-click tools](docs/screenshots/dashboard.png)](https://inglisting.com)

**Quick links:** [Download](#download-and-install) | [Features](#features) | [How it works](#how-it-works) | [FAQ](#frequently-asked-questions) | [Full feature guide](docs/FEATURES.md) | [inglisting.com](https://inglisting.com)

---

## Table of contents

1. [Download and install](#download-and-install)
2. [How it works](#how-it-works)
3. [Features](#features)
   - [AI listing creator](#ai-listing-creator-from-a-name-url-or-photo)
   - [Listing editor](#listing-editor-built-for-ebay)
   - [Item specifics autofill and readiness score](#ebay-item-specifics-autofill-and-pre-publish-readiness-score)
   - [Listings dashboard](#listings-dashboard-manage-your-live-ebay-inventory)
   - [Photo library, background remover and photo editor](#photo-library-ebay-background-remover-and-photo-editor)
   - [Opportunity Finder](#opportunity-finder-ebay-price-research-and-sourcing)
   - [Local Deals](#local-deals-find-things-to-flip-near-you)
   - [Deal Radar](#deal-radar-saved-searches-that-run-themselves)
   - [Snap and Source](#snap-and-source-buy-or-pass-in-seconds)
   - [Under-market auction finder](#under-market-auction-finder-ebay-sniper-research)
   - [Lot Analyzer](#lot-analyzer-should-you-buy-this-pallet)
   - [Rising Now](#rising-now-buy-before-prices-climb)
   - [Spend My Budget](#spend-my-budget-the-best-basket-for-your-cash)
   - [Price Position](#price-position-are-you-behind-cheaper-listings)
   - [Offers to Watchers](#offers-to-watchers-turn-watchers-into-buyers)
   - [Rescue Aging Stock](#rescue-aging-stock-and-recover-lost-sales)
   - [Ad Rate Advisor](#ad-rate-advisor-promoted-listings-without-overpaying)
   - [Ship Smart](#ship-smart-real-shipping-costs)
   - [Listing Copilot](#listing-copilot-fix-the-whole-account)
   - [Where to Sell](#where-to-sell-ebay-facebook-marketplace-craigslist-or-mercari)
   - [Money Made](#money-made-profit-tracking)
   - [Tax Pack](#tax-pack-set-aside-and-estimated-payments)
   - [Store Plan](#store-plan-which-ebay-store-tier-is-cheapest)
   - [Restock List](#restock-list-what-to-buy-again)
   - [Deal Pipeline](#deal-pipeline-track-money-in-motion)
   - [Settings and connections](#settings-connection-checks-and-fee-profile)
   - [Cross-listing](#cross-listing-facebook-marketplace-mercari-and-amazon)
4. [Who it is for](#who-it-is-for)
5. [Why ING Listing Engine](#why-ing-listing-engine) and [how it compares](#how-it-compares)
6. [System requirements](#system-requirements)
7. [First-time setup](#first-time-setup)
8. [Privacy and security](#privacy-and-security)
9. [Frequently asked questions](#frequently-asked-questions)
10. [Troubleshooting](#troubleshooting)
11. [Pricing, links and support](#pricing-links-and-support)

> **Note on the name in screenshots:** the desktop app's interface is branded **"SnapWorth by ING"** (a product of ING Mining LLC). It is the same application as ING Listing Engine / ING eBay AutoLister. All screenshots in this repository use made-up sample data, not a real eBay account.

---

## Download and install

**[Download the latest Windows installer from GitHub Releases](https://github.com/essquireo0o/eBayAutoLister/releases/latest)** (`ING-AutoLister-Setup-<version>.msi`) or from **[inglisting.com](https://inglisting.com)**.

1. Download and run the MSI installer.
2. Approve the Windows prompt. The app installs for the logged-in user and starts with Windows (a tray icon lets you open or quit it).
3. Your browser opens the app at `http://localhost:9332`.
4. Follow the on-screen **Get started** checklist: add your Claude (Anthropic) API key, connect your eBay account, and you are ready to list.

Prefer not to install anything? Try the hosted version at **[app.inglisting.com](https://app.inglisting.com)**.

---

## How it works

1. **Start a listing the fast way.** Type a product name, paste a product or supplier URL, drop in a photo, or paste a whole collection page for bulk import.
2. **AI fills it in.** Claude reads the source and drafts the title (up to eBay's 80 characters), subtitle, category, condition, item specifics, HTML description, price, package size and photos.
3. **Check the numbers.** Recent eBay sold prices, your take-home after fees and shipping, and a pre-publish readiness score show whether the listing is ready and priced to sell.
4. **Polish the photos.** Remove backgrounds, crop, rotate, adjust and reuse stock photos from your photo library.
5. **Publish to eBay.** One click sends the listing through eBay's Sell API. Save drafts any time and reopen them later.
6. **Grow.** Use the sourcing, pricing and reporting tools to find what to list next, fix what is not selling and see what you actually earned.

---

## Features

Every screenshot below shows the real application running with invented sample products and numbers.

### AI listing creator: from a name, URL or photo

[![AI Listing page with product research, import from URL, bulk catalog import and AI listing assistant](docs/screenshots/ai-listing.png)](docs/FEATURES.md#ai-listing-creator)

The **AI Listing** page is the heart of the **eBay auto lister**. There are several ways to begin, all driven by Claude AI:

- **AI Product Research / Auto-Fill:** type a product name such as "Vintage Canon AE-1 35mm Film Camera" and the app researches specs, photos and sold prices, then builds a full listing.
- **Import From URL:** paste a manufacturer, supplier, Amazon, Alibaba or existing eBay listing link and the AI extracts the details.
- **Bulk Catalog Import:** paste a category or collection page and generate listings for every product on it, each opening in its own draft tab.
- **AI Listing Assistant:** give plain-language instructions such as "shorten the title", "lower price 10%" or "optimize for SEO" and the AI rewrites the listing for you.

Because it is an **AI product description generator** that understands eBay, it writes titles that use the available 80 characters, structured HTML descriptions with spec tables, and honest condition notes. You review everything before anything is published.

Each route ends in the same editor, so it does not matter whether a listing began as a model number, a supplier link or a photo of a box on your bench. Drafts live in their own tabs, **Save Draft** keeps them on your computer and autosave protects unfinished work if the app restarts.

### Listing editor built for eBay

[![Listing editor showing title, subtitle, category, condition and photo slots filled in by AI](docs/screenshots/listing-editor.png)](docs/FEATURES.md#listing-editor)

The editor mirrors what eBay needs: title with a live character counter, subtitle, category search and browse, condition and condition notes, brand and identifiers, a rich description (readable, HTML and preview views), pricing, quantity, Best Offer with auto-accept and auto-decline, package type and dimensions, handling time and item location. Up to six picture slots hold your photos, and a **Find the words buyers search** button suggests keywords your title may be missing.

[![Pricing and quantity section with one-click markup buttons and Best Offer settings](docs/screenshots/pricing-and-best-offer.png)](docs/FEATURES.md#pricing-tools)

Pricing has one-click markup buttons (+20% to +200%) and a **take-home** calculator that subtracts your cost, shipping label and eBay fees so you know what each sale really earns before you list.

Fixed-price listing options, shipping package, handling time and your business policies sit in the same form, and your saved **listing defaults** pre-fill the fields that rarely change. For anyone coming from the standard eBay listing form, the structure is familiar; the difference is that most of it arrives already filled in.

### eBay item specifics autofill and pre-publish readiness score

[![Item specifics panel with required and recommended fields, suggestions and the readiness score](docs/screenshots/item-specifics-autofill.png)](docs/FEATURES.md#item-specifics-autofill-and-readiness)

Missing **item specifics** are one of the most common reasons listings get fewer views. The editor asks eBay which specifics your category requires or recommends, shows them as labeled fields (dropdowns where eBay allows only certain values), and offers suggestions taken from your own title, description and identifiers, each with its source, so nothing is filled in silently. A **readiness score** (for example 94, "Excellent") sits above the Publish button and lists what is blocking the listing or costing you sales.

Suggestions are graded by confidence, and **Fill from my listing** only applies the high and medium ones. A value you typed yourself is left alone unless eBay would reject it. The score is advisory, so you can still publish past a warning when you know better than the checklist.

### Listings dashboard: manage your live eBay inventory

[![Listings table of active eBay listings with price, quantity, SKU, status, category, watchers and edit buttons](docs/screenshots/listings-table.png)](docs/FEATURES.md#listings-dashboard)

Connect your account and the dashboard loads your active listings as photo cards or a sortable table: price, quantity, SKU, listing ID, status, category, last updated and watcher count, with one-click **Edit** and a link to the live eBay page. Summary tiles show active listings, inventory quantity, catalog value and items that need review, and a Recent Activity feed records what the app has done.

A search box finds any listing by title, SKU, listing ID or category, and the dashboard adds three quick starts: find sourcing opportunities, create a new AI listing, or **Roll the Dice** across categories when you have no keyword in mind. Before you connect eBay it shows sample listings so you can look around.

### Photo library, eBay background remover and photo editor

[![Photo library organised by product model with drag and drop upload and remove background option](docs/screenshots/photo-library.png)](docs/FEATURES.md#photo-library)

The **Photo Library** keeps your own real photos organised by product model. Shoot a model once and every matching used listing can reuse those photos with a representative-photo disclosure. Tick **Remove background on upload** to use the built-in **eBay background remover** for clean white-background cutouts.

[![Built-in photo editor with crop, rotate, adjust, filter, text, shape, draw, erase, blur and background tools](docs/screenshots/photo-editor.png)](docs/FEATURES.md#photo-editor)

The built-in **photo editor** includes crop with a rule-of-thirds grid, rotate and flip, adjustments, filters, text, shapes, freehand drawing, erase, blur and background removal, with undo and redo. You can also pair an iPhone with the app from Settings and use it as a camera, and an optional AI image generator (a local Stable Diffusion server or OpenAI) can draw a product picture when you have none.

Keeping one folder per model pays off for anyone selling the same used items repeatedly, such as electronics, tools, cameras or parts: the photos are taken once, stay yours and are one click away the next time that model comes in.

### Opportunity Finder: eBay price research and sourcing

[![Opportunity Finder showing profitable resale candidates priced against real eBay sold comps](docs/screenshots/opportunity-finder.png)](docs/FEATURES.md#opportunity-finder)

Before you buy or list, know whether it is worth it. The **Opportunity Finder** sweeps categories of real **eBay sold-comp** history, keeps only products with real margin and real demand, and then looks for where each one can be bought today (eBay, plus Craigslist and Facebook Marketplace when you add a ZIP code). Profit subtracts eBay's final value fee and shipping, and each row shows the most you can pay and still make money. A **Supplier File Analyzer** reads a wholesale price list or a photo of one and prices every line against sold data. It is a practical **Terapeak alternative** for quick pricing decisions, and it can also use your own Terapeak login when you connect one.

Insight panels highlight high sell-through products, low-competition niches, pricing recommendations and seasonal demand, so **eBay product research** starts from evidence about what has actually sold rather than from a hunch.

### Local Deals: find things to flip near you

[![Local deals from Craigslist and Facebook Marketplace priced against eBay sold comps with net profit, ROI and maximum price to pay](docs/screenshots/local-deals.png)](docs/FEATURES.md#local-deals)

Add a ZIP code and a distance in the Opportunity Finder and the app searches **Craigslist and Facebook Marketplace** around you, then prices each find against eBay sold comps. Every row shows what the seller is asking, your net profit after fees, how many days until the cash comes back and the most you should pay. It is **retail arbitrage and local flipping software** in one table.

Filter to deals that clear a profit floor or are backed by real sold data, use **What to say** for help negotiating, and press **Track** to move a deal into the pipeline. Facebook results need your own connected Facebook session.

### Deal Radar: saved searches that run themselves

[![Deal Radar feed of saved searches with profit bars and alerts](docs/screenshots/deal-radar.png)](docs/FEATURES.md#deal-radar)

Save a search (what, where, how far, and the smallest profit worth driving for) and **Deal Radar** re-runs it on a schedule, prices every result against sold comps and alerts your desktop when something clears your bar. Quiet hours silence the notification but never the scan, so overnight finds are waiting at breakfast.

This is deal alerting for resellers who cannot refresh classifieds all day. Each alert carries the ask, the likely resale price, net profit, return on investment and the most to pay, and can be dismissed or added to the Deal Pipeline.

### Snap and Source: buy or pass in seconds

[![Snap and Source page giving a BUY or PASS verdict with resale price, net after fees and max price to pay](docs/screenshots/snap-and-source.png)](docs/FEATURES.md#snap-and-source)

Standing in a shop or looking at a marketplace link? Paste the link or snap a photo, add the asking price and get a one-word answer, **BUY or PASS**, with the resale price, what is left after eBay fees and shipping, and the most you can pay. Leave the price blank to get the maximum price instead. It uses the same sold comps and fee profile as the rest of the app, and it reports how many comparable sales back the verdict.

The verdict also shows the break-even price and roughly how long the cash will be tied up. Correct the product name if the photo was read wrong and price it again, which matters when two similar models sell for very different money.

### Under-market auction finder (eBay sniper research)

[![Auction finder listing eBay auctions and Buy It Nows priced under sold-comp median with a max bid for each](docs/screenshots/auction-sniper.png)](docs/FEATURES.md#under-market-auction-finder)

The shortest flip is buying on eBay and relisting at market. This screen finds live auctions and Buy It Nows priced under the sold median and gives each a **maximum bid** that still leaves your target profit after fees and shipping. It is a research tool: it shows you the number, and you place the bid yourself on eBay.

Leave the search box empty and it looks for products you have already sold before. Auctions that are still many hours from closing are set aside as too early to price, because their current bid says little about where they will finish.

### Lot Analyzer: should you buy this pallet?

[![Lot Analyzer verdict BUY IT with net profit, break-even price and per-line resale values](docs/screenshots/lot-analyzer.png)](docs/FEATURES.md#lot-analyzer)

Paste a manifest (or drop a CSV, text file or photo of one), enter the asking price, and every line is priced against sold comps with its own fees and shipping. You get net profit, the highest price at which the lot is still a buy, and the few lines that carry most of the value, which are the ones to inspect before you pay.

This is a **liquidation pallet profit calculator** for return lots and wholesale manifests. The manifest "retail value" is shown for context only, never used as the resale price. The screen is not in the sidebar; open `http://localhost:9332/#lots`.

### Rising Now: buy before prices climb

[![Rising Now chart ranking products whose sold prices and sales volume are climbing](docs/screenshots/rising-now.png)](docs/FEATURES.md#rising-now)

Because the sold-comp database records a price and date on every sale, the app can measure which products are selling for more, and more often, than a window ago. Each trend shows the maximum you can pay today and what the climb is worth per unit if it holds.

The same measurement powers the **Market Pulse** card on the dashboard. A trend describes the past and is not a promise, so the screen shows how many dated sales stand behind each number. It opens at `http://localhost:9332/#trends`.

### Spend My Budget: the best basket for your cash

[![Spend My Budget picks the combination of deals that earns the most profit for a given amount of cash](docs/screenshots/spend-my-budget.png)](docs/FEATURES.md#spend-my-budget)

You have a number in your pocket. The best deal on the board may eat the whole budget and block two smaller ones that earn more together. **Spend My Budget** solves for the exact set of deals that maximises profit, shows what that beats, how long each dollar is tied up and what the next slice of cash would buy.

Hold some cash back, require your money returned within a set time, or include deals you have already tracked. It works from your latest local scan plus the Deal Pipeline, so run a search first.

### Price Position: are you behind cheaper listings?

[![Price Position ranking each listing among competing listings by delivered price](docs/screenshots/price-position.png)](docs/FEATURES.md#price-position)

Sold comps tell you what buyers paid; **Price Position** shows what buyers are looking at. For each live listing it pulls competing listings, ranks you on delivered price (item plus shipping), and says what price would put you at the front of the shelf and whether your break-even allows it.

The screen is read-only and is worth checking before you pay for ads or cut prices: if a listing is already the cheapest on the shelf and still not selling, price is probably not the problem.

### Offers to Watchers: turn watchers into buyers

[![Offers to Watchers sizing private discounts for listings that have watchers](docs/screenshots/offers-to-watchers.png)](docs/FEATURES.md#offers-to-watchers)

The app finds listings people are watching and sizes a private discount for each, deep enough to close and never below your break-even plus the profit you want to keep. Your public price does not change, and nothing is sent until you confirm.

You see watchers, listing age, market price, suggested discount, what the buyer would pay and what you would keep, side by side. Preview the offers before sending; eBay decides which listings are eligible.

### Rescue Aging Stock and recover lost sales

[![Rescue Aging Stock with dated markdown ladders that stop at break-even and bundle suggestions](docs/screenshots/rescue-aging-stock.png)](docs/FEATURES.md#rescue-aging-stock)

Find the listings where your money has been sitting for months and get a dated ladder of price drops that stops at your break-even, plus bundles that pair a slow mover with something that sells. A companion **Recover Lost Sales** screen reviews listings that ended unsold, works out why, suggests a relist price and finds bidders on ended auctions who can receive a Second Chance Offer.

[![Recover Lost Sales page for unsold ended listings with relist prices and second chance offers](docs/screenshots/lost-sales-relist.png)](docs/FEATURES.md#recover-lost-sales)

Only the price drop due today is ever sent to eBay, and only when you apply it. Later steps remain a plan you can change, and suggested bundles are yours to list. **Recover Lost Sales** opens at `http://localhost:9332/#relist`.

### Ad Rate Advisor: Promoted Listings without overpaying

[![Ad Rate Advisor comparing promoted listings ad rates to margin for each listing](docs/screenshots/ad-rate-advisor.png)](docs/FEATURES.md#ad-rate-advisor)

Promoted Listings fees are charged on the whole sale, shipping included. The advisor checks each ad rate against your actual margin, finds the rate that leaves the most money after eBay's cut and flags listings where the fee is larger than the profit.

eBay publishes no API for the ad rate a listing currently runs, so you tell the app your rate. The expected lift in sales is labelled as a model estimate rather than presented as fact.

### Ship Smart: real shipping costs

[![Ship Smart quoting every carrier service by zone from your ZIP code](docs/screenshots/ship-smart.png)](docs/FEATURES.md#ship-smart)

Instead of one flat shipping figure, **Ship Smart** estimates the actual box from a title or your weight and dimensions, calculates dimensional weight and prices carrier services across the country from your ZIP code. A leak scan compares the real label cost with the figure your profit numbers have been assuming. Rates are calibrated estimates, not live carrier quotes.

It also compares ways of charging, such as flat or free shipping, by what you keep and what you risk on a far-away buyer. Accurate postage is the difference between a profitable flip and a loss on heavy items.

### Listing Copilot: fix the whole account

[![Listing Copilot scanning policies, categories and listing copy across the whole eBay account](docs/screenshots/listing-copilot.png)](docs/FEATURES.md#listing-copilot)

Scan your account read-only and review every proposed change before anything is applied: tidy near-duplicate business policy names, spot missing or catch-all categories, and let the AI rewrite titles, subtitles, descriptions and empty item specifics in one pass. Rewrites are saved as eBay drafts that you publish yourself.

This is **bulk eBay listing optimisation** for existing inventory rather than new items: useful for an older store full of short titles, missing secondary categories and policies named "copy of copy". Pick individual listings or rewrite them all.

### Where to Sell: eBay, Facebook Marketplace, Craigslist or Mercari?

[![Where to Sell comparing take-home money on eBay, Facebook Marketplace, Craigslist and Mercari for one item](docs/screenshots/where-to-sell.png)](docs/FEATURES.md#where-to-sell)

The highest price is not always the most money. **Where to Sell** takes one item and compares what you would keep on each venue after selling fees, shipping and packaging: eBay priced from sold history, local venues from what nearby sellers are currently asking. Where it has no price data it says so and shows the price you would need to beat eBay.

It helps you decide what to ship and what to hand over for cash. Open it at `http://localhost:9332/#wheretosell`.

### Money Made: profit tracking

[![Money Made dashboard with net profit by month, margin, return on money spent and eBay fees paid](docs/screenshots/money-made.png)](docs/FEATURES.md#money-made)

**Money Made** reports money already in the bank rather than forecasts: net profit this month and all time, average per sale, return on money spent, margin, gross sales and eBay fees, with a monthly profit chart and a per-sale table. Your sales sync automatically once eBay is connected, and you can log a flip by hand.

It works as a simple **eBay profit calculator and bookkeeping view**: enter what you paid for each SKU and revenue turns into true profit. Use **Log a Flip** for local cash sales that never touched eBay.

### Tax Pack: set-aside and estimated payments

[![Tax Pack showing the amount to set aside, federal and self-employment tax estimates and payment windows](docs/screenshots/tax-pack.png)](docs/FEATURES.md#tax-pack)

The **Tax Pack** estimates how much of your profit to set aside for federal and self-employment tax at the rate you choose and shows the IRS estimated-payment windows. These are estimates to plan with, not tax advice.

Export a **Schedule C summary** or every individual sale as CSV to hand to your accountant or spreadsheet.

### Store Plan: which eBay Store tier is cheapest

[![Store Plan costing every eBay Store tier against your listing volume](docs/screenshots/store-plan.png)](docs/FEATURES.md#store-plan)

Store subscriptions are billed every month whether you sell or not. **Store Plan** costs every published US tier against your listing counts and tells you which plan saves the most over a year. It changes nothing on eBay; you switch plans on eBay's own Store page.

Enter the plan you are on today and whether you pay monthly or annually, and the comparison shows the cheapest tier at your current listing count, or at a different count you are planning for.

### Restock List: what to buy again

[![Restock List ranking proven sellers to buy again and slow lines not to reorder](docs/screenshots/restock-list.png)](docs/FEATURES.md#restock-list)

Built from your own completed sales, the **Restock List** shows what to go and buy again, what is sitting idle with nothing listed, and what not to buy again.

Products are ranked by what each earns per month, return on cash or profit per unit, so a cheap item that sells often is not buried under one expensive sale.

### Deal Pipeline: track money in motion

[![Deal Pipeline tracking deals from spotted to bought, listed and sold with expected and actual profit](docs/screenshots/deal-pipeline.png)](docs/FEATURES.md#deal-pipeline)

Track a deal from the moment you spot it: expected profit, what you paid, when it went live and what it actually earned. The board shows how much money is out in the world and which deal is costing you by sitting still. It is your own record and never touches eBay.

Over time it also compares what you projected with what you actually made, which shows how far to trust your own buying estimates.

### Settings, connection checks and fee profile

[![Settings page with connection checks, required setup, optional extras, fee profile and listing defaults](docs/screenshots/settings.png)](docs/FEATURES.md#settings)

**Settings** has one-click connection tests (eBay token, an authenticated API call, saved browser logins and the comps service), required setup, optional extras, a **fee profile** so every profit figure uses your real fee assumptions, and **listing defaults** (postal code, handling time, package size and seller policies) that pre-fill every new listing.

Connection tests report which link is broken (a lapsed eBay sign-in, a refused key or an unreachable service) so you know what to fix. The same page holds optional iPhone camera pairing and AI photo generation.

### Cross-listing: Facebook Marketplace, Mercari and Amazon

The listing editor includes a cross-listing export that rewrites a finished eBay listing for Facebook Marketplace, Mercari and Amazon, adjusting titles, conditions and descriptions to each site's rules and re-deriving prices so your take-home stays the same after their fees. See the [feature guide](docs/FEATURES.md#cross-listing) for details.

The export produces text and CSV for you to use on those sites; it does not log in to them or post on your behalf.

---

## Who it is for

- **High-volume eBay sellers** who are tired of typing the same fields by hand.
- **Resellers and flippers** who source from retail, thrift, liquidation, Craigslist and Facebook Marketplace and need fast buy-or-pass decisions.
- **Dropshippers and catalog sellers** turning supplier price lists and product pages into listings in bulk.
- **Part-time and side-hustle sellers** who want clear profit and tax set-aside numbers without a spreadsheet.
- **Store owners** managing aging inventory, Promoted Listings spend and Store subscription costs.

## Why ING Listing Engine

- **One tool for the whole flip:** sourcing, pricing, listing, photos, repricing and reporting live in one app instead of six browser tabs.
- **Profit-first:** nearly every screen subtracts eBay fees, shipping and your cost so you see net money, not just sale prices.
- **AI that shows its work:** suggestions list their source, nothing is written to a listing silently, and nothing reaches eBay until you confirm.
- **Runs on your PC:** the Windows app keeps your settings and listing database on your computer in `%LOCALAPPDATA%\ING AutoLister`.
- **Honest limits:** shipping rates are estimates, market prices are drawn from sold comparables and are not guarantees, and tax figures are estimates, not advice.

## How it compares

An honest summary of where this app fits and where something else may serve you better.

| If you use | It is good at | What ING Listing Engine adds | Choose the other if |
|---|---|---|---|
| eBay's own listing form and Seller Hub | Free, official, always current with eBay's rules, includes some AI writing help | Listings from URLs, photos and catalog pages, readiness scoring, profit after fees on every screen | You list a few items a month |
| Terapeak (Product Research in Seller Hub) | eBay's own sales data | Buy-or-pass verdicts, max price to pay and local supply next to the comps | You want eBay's first-party data and nothing else |
| Cross-listing services | Posting and delisting across many marketplaces automatically | Rewritten export text and prices for three other sites | Automatic multi-site posting is what you need |
| Auction sniping tools | Placing bids at the last second | Finding under-market auctions and working out the maximum bid | You want bids placed for you |
| A spreadsheet | Total control | Sales import, profit, tax set-aside and restock ranking without typing | Your volume is small and you like your sheet |

**Limits to know about:** the installer is Windows only, the AI features need your own paid Claude API key, sold-comp coverage is thinner for rare items, and shipping and tax figures are estimates.

## System requirements

- Windows 10 or Windows 11 (64-bit).
- An internet connection.
- A Claude (Anthropic) API key for the AI features. Typical AI cost is a small fraction of a dollar per listing.
- An eBay seller account to publish and manage live listings (the app also runs in a sample-data mode before you connect).
- A modern browser (Chrome, Edge or Firefox) for the interface at `http://localhost:9332`.

## First-time setup

1. **Add your Claude API key** in the Get started checklist (create one at [console.anthropic.com](https://console.anthropic.com)). It is stored on your computer.
2. **Connect eBay.** Click *Log into eBay* and approve access. Depending on your build, eBay developer app keys may already be provided; if not, create a Production application at [developer.ebay.com](https://developer.ebay.com), add the App ID, Cert ID and RuName in Settings, and note that eBay must approve production API access for new developer accounts.
3. **Choose your business policies** (shipping, payment, returns) and optional listing defaults.
4. **Optional:** connect Terapeak or Facebook Marketplace for extra research and local sourcing, set up AI photo generation, and pair an iPhone camera.

## Privacy and security

- The Windows app runs locally and stores your API key, eBay tokens, saved logins, listing database and generated photos under `%LOCALAPPDATA%\ING AutoLister` on your own computer.
- To write listings, the app sends the product text, URLs and photos you choose to the Anthropic Claude API, and it calls eBay's APIs with your own authorised token. Review Anthropic's and eBay's terms for how those services handle data.
- Every screenshot in this repository uses fictional sample data.
- Report a security concern to ns@ingmining.com.

## Frequently asked questions

### What is ING Listing Engine?
ING Listing Engine (ING eBay AutoLister) is Windows software that uses AI to create eBay listings, research sold prices, manage inventory and report profit. It is made by ING Mining LLC.

### How do I create an eBay listing with AI?
Open **AI Listing**, then type a product name, paste a product URL, drop in a photo or paste a catalog page. The AI fills the title, category, item specifics, description, price and shipping. Review it and click **Publish to eBay**.

### Can I bulk list items on eBay with this tool?
Yes. **Bulk Catalog Import** takes a collection or category page URL and opens a pre-filled draft tab for each product so you can review and publish them one by one.

### Does it fill in eBay item specifics automatically?
Yes. The editor asks eBay which specifics your category requires or recommends, fills what it can from your title, description and identifiers, offers suggestions with their source, and shows what is still missing before you publish.

### Does it remove photo backgrounds?
Yes. The Photo Library and editor include background removal, along with crop, rotate, adjust, filters, text, shapes, drawing, erase and blur.

### How does it help with eBay price research?
It prices items against real eBay sold comparables and shows average, median, low and high sold prices, your net after fees and shipping, and the maximum you can pay. It is a quick alternative to manual sold-listing research, and you can optionally connect your own Terapeak login.

### Is it a Terapeak alternative?
For everyday pricing decisions, yes: sold comps, profit after fees and buy-or-pass verdicts are built in. Terapeak itself is an eBay Seller Hub product with its own data, and ING Listing Engine can use your Terapeak session if you connect one.

### Is it an eBay sniper?
It includes an under-market auction finder that computes a maximum bid for each auction. It is a research tool: it shows the number and you place the bid on eBay yourself.

### Can I cross-list to Facebook Marketplace, Mercari or Amazon?
The editor can export a finished listing rewritten for those sites, with prices re-derived so your take-home stays the same after each site's fees.

### Does it track profit and taxes?
Yes. **Money Made** reports profit by month, margin and return on money spent, and **Tax Pack** estimates how much to set aside and shows estimated-payment windows. These are estimates, not tax advice.

### Do I need my own API keys?
You need a Claude (Anthropic) API key for the AI features and an eBay account connection to publish. Some builds ship with eBay app credentials so you do not need to create a developer account.

### Is my data safe?
Your settings, tokens and listing database stay on your PC. Product content you analyse is sent to the Claude API and listings are sent to eBay through its official API.

### Does it work on Mac or phone?
The installer is for Windows. A hosted web version is available at [app.inglisting.com](https://app.inglisting.com), and the desktop app can pair with an iPhone camera over your local network.

### How much does it cost?
See [inglisting.com](https://inglisting.com) for current pricing and licensing. Your own costs are the Claude API usage and normal eBay fees.

### Will it publish things without asking me?
No. Scans and advisors are read-only, rewrites are saved as drafts or shown as previews, and price changes, offers and relists are sent only after you confirm.

## Troubleshooting

- **The app does not open in the browser:** go to `http://localhost:9332` manually and check the ING tray icon.
- **"Port 9332 is in use":** the app always uses that address because eBay sign-in returns to it. If another copy is running, launching again simply opens it; otherwise close the program holding the port.
- **eBay token expired:** open Settings and click Connect eBay again.
- **AI analysis fails:** check the Claude API key and that your Anthropic account has credit.
- **Publish fails with "Developer account not authorized":** eBay must approve production API access for your developer application.
- **Uninstall:** use Add or Remove Programs, or `Uninstall-INGAutoLister.bat`.

## Pricing, links and support

- Website and downloads: **[inglisting.com](https://inglisting.com)**
- Hosted app: **[app.inglisting.com](https://app.inglisting.com)**
- Latest releases: **[GitHub Releases](https://github.com/essquireo0o/eBayAutoLister/releases)**
- Full feature guide: **[docs/FEATURES.md](docs/FEATURES.md)**
- Contact: ns@ingmining.com

## Built with

[Claude AI](https://anthropic.com) for analysis and writing, the [eBay Sell API](https://developer.ebay.com) for publishing and inventory, ASP.NET Core 10 for the local server and vanilla JavaScript for the interface.

---

*ING Listing Engine is a product of ING Mining LLC. eBay is a trademark of eBay Inc. and Terapeak is an eBay product; this project is not affiliated with or endorsed by eBay. Copyright (c) 2026 ING Mining LLC. All rights reserved.*
