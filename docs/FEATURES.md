# ING Listing Engine Feature Guide: AI eBay Listing, Pricing Research and Seller Tools

This is the long-form feature guide for **ING Listing Engine** (ING eBay AutoLister), AI-powered **eBay listing software for Windows** from ING Mining LLC. For a quick overview, installation links and the FAQ, return to the [project README](../README.md). Download and pricing information is at **[inglisting.com](https://inglisting.com)**, and a hosted web version runs at **[app.inglisting.com](https://app.inglisting.com)**.

All screenshots use invented sample products and numbers. The desktop interface is labelled "SnapWorth by ING" (a product of ING Mining LLC); it is the same application.

## Contents

- [Create listings](#create-listings): [AI listing creator](#ai-listing-creator), [Listing editor](#listing-editor), [Pricing tools](#pricing-tools), [Item specifics autofill and readiness](#item-specifics-autofill-and-readiness), [Drafts](#drafts-and-autosave), [Cross-listing](#cross-listing)
- [Photos](#photos): [Photo library](#photo-library), [Photo editor](#photo-editor)
- [Manage inventory](#manage-inventory): [Listings dashboard](#listings-dashboard), [Price Position](#price-position), [Offers to Watchers](#offers-to-watchers), [Rescue Aging Stock](#rescue-aging-stock), [Recover Lost Sales](#recover-lost-sales), [Ad Rate Advisor](#ad-rate-advisor), [Ship Smart](#ship-smart), [Listing Copilot](#listing-copilot)
- [Find what to sell](#find-what-to-sell): [Opportunity Finder](#opportunity-finder), [Local Deals](#local-deals), [Deal Radar](#deal-radar), [Snap and Source](#snap-and-source), [Under-market auction finder](#under-market-auction-finder), [Lot Analyzer](#lot-analyzer), [Rising Now](#rising-now), [Spend My Budget](#spend-my-budget), [Where to Sell](#where-to-sell)
- [Know your numbers](#know-your-numbers): [Money Made](#money-made), [Tax Pack](#tax-pack), [Store Plan](#store-plan), [Restock List](#restock-list), [Deal Pipeline](#deal-pipeline)
- [Setup](#setup): [Settings](#settings), [Requirements](#requirements-and-data-storage)

---

## Create listings

### AI listing creator

![AI Listing page with Auto-Fill product research, import from URL, bulk catalog import and AI listing assistant](screenshots/ai-listing.png)

The **AI Listing** page turns almost any starting point into a complete eBay listing draft. It is the core of the **AI eBay lister**, and every entry point feeds the same editor so you can review before publishing.

**Auto-Fill by product name.** Type something like "Vintage Canon AE-1 35mm Film Camera". The AI researches the item, finds specifications and photos, pulls recent sold prices for context and builds a full listing: title, subtitle, category, condition, brand, model, item specifics, an HTML description and a suggested price.

**Import from URL.** Paste a link to a manufacturer page, supplier page, Amazon or Alibaba product or an existing eBay listing. The app reads the page and extracts the details into the listing form.

**Photo analysis.** Drop a product photo into the photo area and the AI reads the image and fills the fields it can see, which is especially useful for used items you are photographing yourself.

**Bulk Catalog Import.** Paste a category or collection URL and choose **Import All**. Every product on the page becomes its own draft tab with the form pre-filled, so a supplier catalog of dozens of products becomes a stack of reviewable drafts instead of dozens of manual entries.

**AI Listing Assistant.** After the first draft exists you can keep working in plain language. Instructions such as "shorten the title", "lower price 10%", "optimize for SEO" or "target collectors" are applied to the open listing. An **Improve SEO + Description** action rewrites the copy buyers search on.

The AI is Claude from Anthropic, accessed with your own API key, so costs scale with use and are typically a small fraction of a dollar per listing.

### Listing editor

![Listing editor with title, subtitle, category, condition and photo slots](screenshots/listing-editor.png)

The editor follows eBay's own structure so nothing is missed at publish time:

- **Title and category.** Title with a live counter against eBay's 80-character limit, a 55-character subtitle, category search with a **Browse** tree, and an optional secondary category. A **Find the words buyers search** button checks the title against what competing and sold listings use and offers missing keywords. Nothing is added unless you click it.
- **Condition.** The eBay condition list plus a free-text condition description.
- **Product identifiers.** Brand, MPN, UPC, EAN and ISBN.
- **Description.** Readable, HTML and preview views so you can edit visually or in markup.
- **Photos.** Up to six picture slots with drag and drop, background removal and an edit button that opens the [photo editor](#photo-editor).
- **Shipping package.** Package type, weight in pounds and ounces, dimensions, handling time and item location.
- **Listing options.** Fixed price listing, duration and Best Offer.

### Pricing tools

![Pricing and quantity section with markup buttons, best offer and take-home calculator](screenshots/pricing-and-best-offer.png)

The pricing block includes one-click **markup buttons** (+20% up to +200%) that raise Buy It Now price from your cost, quantity and per-buyer limits, and **Best Offer** with auto-accept and auto-decline thresholds. The **Your take-home on this sale** calculator takes what you paid, your shipping label cost and what the buyer pays for shipping, applies eBay fees from your [fee profile](#settings) and shows what you actually keep, with a hint about the Promoted Listings rate your margin can carry.

When the AI Listing page researches a name it also loads **recently sold** examples for the same item with average, median, low and high prices and the count of sales, and it says what you would net at the median.

### Item specifics autofill and readiness

![Item specifics with required and recommended fields, suggestions and a readiness score](screenshots/item-specifics-autofill.png)

eBay does not tell you what a category needs until a publish fails. The editor asks eBay (through its Taxonomy API) which item specifics your category requires or recommends and shows them as labeled fields: dropdowns when eBay allows only fixed values, free text with suggestions otherwise. Required specifics are flagged, and "buyers filter by this" marks the ones that drive search filters.

Values are suggested from your own title, description and identifier fields. Each suggestion says where it came from, and the **Fill from my listing** button fills only the high- and medium-confidence ones. A value you typed is never overwritten unless eBay would reject it.

At the bottom of the editor the **readiness score** summarises the listing, for example "94 - Excellent - Ready to publish". It lists blockers that would stop publication and warnings that cost sales (such as too few photos), and many items have a one-click fix whose source is shown on the button. Everything is advisory: the seller can publish past a warning.

### Drafts and autosave

Each listing lives in a draft tab. **Save Draft** stores it locally, **Open All Drafts** reloads saved drafts and **Clear All** wipes the workspace. Work is autosaved, so an interrupted session can be recovered.

### Cross-listing

The editor includes a cross-listing export that takes a finished eBay listing and rewrites it for **Facebook Marketplace, Mercari and Amazon**. Titles, conditions and descriptions follow each site's rules, and prices are re-derived so your take-home stays the same after that site's fees.

---

## Photos

### Photo library

![Photo library organised by model with upload area and remove background option](screenshots/photo-library.png)

The **Photo Library** stores your real photos by product model. Create a folder per model (for example "Canon AE-1"), drop or paste photos in, and optionally tick **Remove background on upload**. Every used listing that matches the model can reuse those photos with a representative-photo disclosure instead of a per-unit photo shoot. This keeps used-item listings honest while saving a lot of time on repeat models.

### Photo editor

![Photo editor with crop, rotate, adjust, filter, text, shape, draw, erase, blur and background tools](screenshots/photo-editor.png)

The photo editor opens from any picture slot. Tools: crop with a rule-of-thirds grid, rotate and flip, adjustments, filters, text, shapes, freehand draw, erase, blur and background removal, plus undo, redo, zoom and fit. **Save Photo** returns the edited image to the same picture slot.

Optional extras in [Settings](#settings): pair an **iPhone** over your local network and use it as a camera, and connect an AI image generator (a local Stable Diffusion server or OpenAI) to draw a product picture when you have none. Listings work fine without either.

---

## Manage inventory

### Listings dashboard

![Listings table showing price, quantity, SKU, status, category, last updated and watchers](screenshots/listings-table.png)

Once eBay is connected the dashboard imports your active listings and shows them as photo cards or as a table with image, title, price, quantity, SKU, listing ID, live status, category, last-updated date and watcher count, plus **Edit** and **View on eBay**. Four tiles summarise active listings, inventory quantity, catalog value (price times quantity) and items that need review. A global search box finds listings by title, SKU, ID or category. Before you connect, the app shows sample listings so you can explore.

![Dashboard with quick actions and summary tiles](screenshots/dashboard.png)

The dashboard also offers three quick starts: **Find Goldmines** (the Opportunity Finder), **New AI Listing** and **Roll the Dice** (sweeps categories with no keyword needed), and a **Market Pulse** card that measures which products' sold prices are moving.

### Price Position

![Price Position ranking listings against cheaper competing listings by delivered price](screenshots/price-position.png)

Sold-comp tools show what buyers paid. **Price Position** shows what buyers see: for each live listing it pulls competing listings, ranks you by delivered price (item plus shipping), and reports how many cheaper copies a buyer scrolls past first, the price that would put you at the front of the shelf and whether your floor allows it. It is read-only and tells you whether a price problem exists before you spend money on offers, markdowns or ads.

### Offers to Watchers

![Offers to Watchers sizing a private discount per watched listing](screenshots/offers-to-watchers.png)

Finds live listings that have watchers and sizes a private discount for each: deep enough to convert, never below your break-even plus the profit you want to keep. The table shows watchers, listing age, your price, market price, suggested offer percentage, what the buyer pays and your net. Your public price does not change, offers expire after about 48 hours, and nothing is sent until you confirm. eBay controls which listings can carry an offer.

### Rescue Aging Stock

![Rescue Aging Stock with dated markdown ladders and bundles](screenshots/rescue-aging-stock.png)

Finds listings where money has sat for months and writes each an escape plan: a dated ladder of price drops that stops at your break-even, and bundles that pair a slow item with one that sells. Only the drop due today is ever sent to eBay; later steps remain your plan. Bundles are suggestions to list yourself.

### Recover Lost Sales

![Recover Lost Sales for ended unsold listings](screenshots/lost-sales-relist.png)

This screen opens from `http://localhost:9332/#relist` (it is not in the sidebar). Every listing that ended unsold is inventory you already own. This screen reads recently ended listings (eBay's unsold list reaches back about 60 days), prices each against sold comps, explains what likely stopped it, suggests a relist price and, for ended auctions, finds bidders who lost and can receive a **Second Chance Offer** at the price they already bid. Nothing is relisted or sent until you confirm.

### Ad Rate Advisor

![Ad Rate Advisor comparing ad rates with margins](screenshots/ad-rate-advisor.png)

Promoted Listings is charged on the whole sale including shipping. The advisor works out what each listing really nets, finds the ad rate that leaves the most money after eBay's cut, and the rate above which the fee exceeds the profit. eBay publishes no API for a listing's current ad rate, so the rate you run today comes from your Fees and costs settings (or a box on the page), and the expected-lift figure is labelled as a model.

### Ship Smart

![Ship Smart pricing carrier services by zone](screenshots/ship-smart.png)

A flat shipping assumption hides a lot of loss: a phone case and a 40 lb machine do not cost the same. **Ship Smart** has a quote tool (enter a title, optionally real weight and dimensions) that estimates the box, applies dimensional weight, prices carrier services across the country from your ZIP and shows what free shipping would really cost. A leak scan compares the true label estimate with the flat figure your profit numbers used and lists the gap per sale, biggest first. Rates are calibrated estimates (usually within about a dollar), not live carrier quotes.

### Listing Copilot

![Listing Copilot account scan](screenshots/listing-copilot.png)

Scans your account read-only and proposes changes you approve one list at a time: standardise near-duplicate business policy names, find listings with missing or catch-all categories, and have the AI rewrite titles, subtitles, descriptions and empty item specifics in one pass. Rewrites are saved as eBay drafts that you publish yourself.

---

## Find what to sell

### Opportunity Finder

![Opportunity Finder with sold-comp driven resale candidates](screenshots/opportunity-finder.png)

The Opportunity Finder sweeps several categories of real eBay sold history at once, keeps products with a real margin and real demand, and hunts for where each can be bought today. Add a ZIP code to include Craigslist and Facebook Marketplace supply as well as eBay. Resale prices are sold comps, never asking prices; profit subtracts eBay's fee and the shipping buyers paid; **max to pay** is the break-even price. Insight cards show high sell-through products, low-competition niches, pricing recommendations and seasonal demand. The **Supplier File Analyzer** reads a wholesale price list or a photo of one, extracts every product and cost and estimates dropship profit against sold comps. Connecting your own Terapeak login is optional.

### Local Deals

![Local deals from Craigslist and Facebook Marketplace priced against eBay sold comps](screenshots/local-deals.png)

With a ZIP code and radius, the Opportunity Finder searches Craigslist and Facebook Marketplace nearby and prices each result against eBay sold comps: asking price, net profit, ROI, days to cash, the most to pay and a suggested offer. **What to say** helps with the negotiation and **Track** adds the deal to the [Deal Pipeline](#deal-pipeline). Facebook results need your own connected session.

### Deal Radar

![Deal Radar feed](screenshots/deal-radar.png)

Save a search with what, where, how far and the smallest profit worth the trip. The radar re-runs it automatically, prices results against the same sold comps and sends a desktop notification when something clears your bar. Quiet hours silence the alert but not the scan, so the feed has everything found overnight. It reads sites like a person would, one search at a time, a few times a day.

### Snap and Source

![Snap and Source verdict](screenshots/snap-and-source.png)

Paste a listing link or photograph an item, add the asking price and get **BUY** or **PASS** with resale price, net after fees and shipping and the most you can pay. With no price it returns the maximum price instead. The verdict grades itself by how many sold comps priced the item, so a result based on one loose sale says so.

### Under-market auction finder

![Under-market auction finder](screenshots/auction-sniper.png)

Finds live eBay auctions and Buy It Nows priced below the sold-comp median and calculates the highest bid that still leaves your target profit after fees, shipping and your assumptions. It also highlights auctions closing within the hour and those too early to price. It never places a bid for you: the max bid is a number you act on yourself. (The screen opens from its own address rather than the sidebar.)

### Lot Analyzer

![Lot Analyzer](screenshots/lot-analyzer.png)

This screen opens from `http://localhost:9332/#lots` (it is not in the sidebar). Paste a manifest or drop a CSV, text file or photo, enter the lot price, and every line is priced against sold comps with its own fees and shipping. The result is net profit, ROI, break-even price, the price you should offer, and the few lines that carry most of the value. A manifest's "retail value" column is shown for context but not trusted. CSV and text are parsed as columns, so no lines are invented; photos are read with AI.

### Rising Now

![Rising Now](screenshots/rising-now.png)

Measures each product's sold price and sale velocity against the window before it and ranks what is climbing, with the most you can pay today and the upside per unit if the climb holds. A trend is a measurement of the past, not a promise. The screen opens from `http://localhost:9332/#trends`.

### Spend My Budget

![Spend My Budget](screenshots/spend-my-budget.png)

Enter your cash and get the exact basket of deals (from your latest local scan plus tracked deals) that maximises profit, what that beats compared with simply buying the top deal, how long each dollar is tied up and what the next slice of cash would buy.

### Where to Sell

![Where to Sell comparing take-home on eBay, Facebook Marketplace, Craigslist and Mercari](screenshots/where-to-sell.png)

Compares what you would keep for one item on each venue after fees, shipping and packaging. eBay is priced from sold history and local venues from current asking prices, and a venue with no data says so. Opens at `http://localhost:9332/#wheretosell`.

---

## Know your numbers

### Money Made

![Money Made](screenshots/money-made.png)

Net profit this month and all time, average per sale, return on money spent, margin, gross sales and eBay fees paid, plus a monthly profit chart (with a table view) and a per-sale list. Sales refresh automatically when eBay is connected, and **Log a Flip** records offline sales. Enter what you paid per SKU to turn revenue into true profit.

### Tax Pack

![Tax Pack](screenshots/tax-pack.png)

Estimates how much to set aside for federal income tax at a bracket you choose, adds self-employment tax automatically, and shows the IRS estimated-payment windows. It exports a Schedule C summary or every sale as CSV. Planning estimates only; it is not tax advice.

### Store Plan

![Store Plan](screenshots/store-plan.png)

Costs eBay's published US Store tiers against your actual listings and says which plan is worth switching to over a year. Nothing changes on eBay; you switch on eBay's Store page.

### Restock List

![Restock List](screenshots/restock-list.png)

From your own completed sales: proven lines sitting idle with nothing listed, products to buy again and products not to buy again, ranked by profit.

### Deal Pipeline

![Deal Pipeline](screenshots/deal-pipeline.png)

Track a deal from spotted to bought, listed and sold with expected and actual profit, and see how much money is in motion and what to do next. It is your own record and never touches eBay.

---

## Setup

### Settings

![Settings](screenshots/settings.png)

Settings includes connection tests that check your eBay token refresh, an authenticated API call, saved browser logins and the comps service; required setup (Claude API key, eBay business policies); optional extras (Terapeak, Facebook Marketplace, AI photo generation, iPhone pairing); **Fees and costs** (your fee profile and Promoted Listings rate); **Listing defaults** (postal code, handling time, package size, policies); and a **This computer** panel showing where data is stored.

### Requirements and data storage

Windows 10 or 11 (64-bit), an internet connection, a Claude API key and an eBay seller account for live publishing. The app serves its interface at `http://localhost:9332`. Settings, tokens, saved logins, the listing database and generated photos live in `%LOCALAPPDATA%\ING AutoLister`.

---

Back to the [README](../README.md) | [inglisting.com](https://inglisting.com) | [Latest release](https://github.com/essquireo0o/eBayAutoLister/releases/latest)

*ING Listing Engine is a product of ING Mining LLC. eBay and Terapeak are trademarks of their owners; this project is not affiliated with or endorsed by eBay.*
