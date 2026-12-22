# RevenueCat entitlements: Snapraisal Pro on app.inglisting.com

2026-12-22. Branch `feat/revenuecat-entitlements` (off `hotfix/policies-hosted` 3cd1a44), worktree
`..\ING eBay AutoLister - RevenueCat`. Not pushed. **On staging, not on production.**

## State

| | |
|---|---|
| Hosted build (`dotnet build -p:Hosted=true`) | 0 warnings, 0 errors |
| Full test suite | 6,437 passed, 0 failed (95 of them new) |
| Hosted Docker image | built in WSL from `git archive` of the branch: `ing-listing-engine:rc-0309533` |
| Staging | running that image at https://ingtest.5.222.78.231.sslip.io, smoke test 19 of 19 passed |
| Production | untouched: same container (up 20 h), same image, same `.env`. The webhook path answers 403 there. |

## Three things to know before the cutover

1. **The RevenueCat entitlement is named `snapraisal_pro`, not `pro`.** I read the project
   (`proj7b66f0e7`, "Snapraisal") with the saved key: it has one entitlement and its identifier is
   `snapraisal_pro`. The app looks for `pro` (`PRO_ENTITLEMENT` in `subscriptionCatalog.ts`) and so
   does the server by default. Until an entitlement with the identifier `pro` exists and the three
   products are attached to it, a purchase unlocks nothing in the app and the server ignores the
   event. Fix in owner step (b). The server side can be pointed elsewhere with
   `REVENUECAT_ENTITLEMENT=snapraisal_pro` (comma-separated list accepted), but the app would still
   need changing, so creating `pro` is the smaller move.

2. **Do not run `deploy-make-env.ps1` + `deploy-push-env.sh` as they stand.** That pair replaces the
   server's whole `.env`, and the live file has drifted from the script. Compared by key name:
   - on the server, not emitted by the script: `Credentials__CompsApiKey`, the six
     `Credentials__Amazon*` values, `Ai__UnlimitedAccounts`;
   - emitted by the script, not on the server: `Credentials__MarketCompsApiUrl` / `...ApiKey` (the
     retired IONOS comps endpoint).

   Pushing its output would remove live sold-comps lookups, Amazon and the unlimited-accounts list.
   `deploy-push-env.sh` also still targets the old server, 178.156.154.41, which is off; the live box
   is 5.222.78.231 (that is where `app.inglisting.com` resolves). I updated `deploy-make-env.ps1` as
   asked and put a warning at its top, and added `deploy-add-revenuecat-env.ps1`, which merges only
   the two RevenueCat keys into the existing file. Step (d) below uses that.

3. **The bots can undo this.** `BackgroundBots\deploy_hosted.ps1` redeploys production from the
   hosted branch. If production is cut over to this image and `hotfix/policies-hosted` does not
   contain this branch, the next bot deploy drops the webhook. Merge first (step d.3).

## What was built

**Subscriptions table** (`Services/SubscriptionStore.cs`). Table `subscriptions` in the same SQLite
file as users and sessions, one row per `user_id`: `status` (active / cancelled / billing_issue /
expired), `product_id`, `entitlement`, `current_period_end` (UTC), `updated_at`, `last_event_type`,
plus `event_at` and `environment`. An event older than the row is refused, so a delayed RENEWAL
cannot hand Pro back after an EXPIRATION.

**Webhook** `POST /api/revenuecat/webhook` (`Services/RevenueCat.cs`).
- `.AllowAnonymous()`, and closed by the `Authorization` header: it must equal
  `REVENUECAT_WEBHOOK_AUTH` (bare, or as `Bearer <value>`), compared in constant time. Wrong,
  missing, or no secret configured: 401, before the body is read.
- It is the one path the CSRF check lets through without a token, by exact match on the path
  constant. `Csrf.cs` said a webhook would have to be exempted there on purpose; this is that. A
  signed-in browser with a valid CSRF token and no secret still gets 401.
- Events: `INITIAL_PURCHASE`, `RENEWAL`, `PRODUCT_CHANGE`, `UNCANCELLATION` (and
  `SUBSCRIPTION_EXTENDED`) set active with the period end; `CANCELLATION` sets cancelled and keeps
  the period end; `BILLING_ISSUE` sets billing_issue and keeps Pro to the period end, or the grace
  period end when RevenueCat sends one; `EXPIRATION` sets expired. Anything else is answered 200 and
  ignored. A `TRANSFER` triggers a background re-read of the accounts it names.
- Account: the first of `app_user_id`, `original_app_user_id`, `aliases[]` that is plain digits and
  an existing ING account. One purchase makes one account Pro.
- Entitlement: an event must name the Pro entitlement to grant. An event naming none can only end a
  subscription already recorded.
- Sandbox events are accepted (TestFlight and App Review buy in sandbox against production); the
  environment is stored on the row.
- The log line carries the outcome, event type and user id. Never the body or the header.

**Pro check** (`SubscriptionEntitlements`). `IsPro(userId)` is status in {active, cancelled,
billing_issue} and `current_period_end > now`, read from the table, never from the client and never
waiting on the network. REST backstop, only when `REVENUECAT_SECRET_KEY` is set: RevenueCat API v2
(`/v2/projects/{id}/customers/{userId}/active_entitlements`; project id and the entitlement id map
are looked up once). It runs when there is no row, or when a paid period ran out with no word. Four
second timeout, at most once per ten minutes per account, and a failure means "not Pro", never an
error. Only `GET /api/subscription/status` waits for it; the gates fire it in the background.

**Status** `GET /api/subscription/status` (signed-in only, answers for the caller's own account,
takes no id from the request):

```json
{ "pro": true, "status": "active", "expiresAt": "2026-12-29T18:48:24.281+00:00",
  "productId": "3337", "willRenew": true,
  "limits":   { "checksPerDay": 30, "checksPerMonth": 300 },
  "features": { "fullHistory": true, "csvExport": true, "noWatermark": true } }
```

`status` is `none` when RevenueCat has never mentioned the account. Free reads 3 / 30 and all three
features false, matching `FREE_LIMITS` / `PRO_LIMITS` in the app's `entitlements.ts`.

**Gates.**
- AI cap (`AiQuotaGate`, `Ai__DailyGenerationLimit`, 200 a day on the server): a subscriber is
  unlimited and still counted, through the same hook PayPal Pro already uses.
- Live sold-comps cap (`LiveCompsBudget`, `LiveComps__DailyLookupLimit`, 100 a day): a subscriber
  gets `LiveComps__ProDailyLookupLimit`, default three times the ordinary cap (300). Raised, not
  removed, because the lookups are a paid pool.
- Full history, CSV export and watermark removal have no server endpoints. The app does them on the
  phone (`HistoryScreen`, `exportcsv.ts`, `ShareFind`). The server's part is the `features` block
  above, so the app can take that decision from the server instead of its own cache.
- Non-subscribers are unchanged: same caps, same endpoints, same answers.
- Desktop build: nothing registered, nothing mapped, both hooks null.

## Not done, and why

- **The server does not refuse scans to non-subscribers.** The app's production gate is "no
  subscription, no scan", but the same endpoints (`/api/analyze`, `/api/snap`) serve every web user
  of app.inglisting.com, so refusing there would lock them out. That needs a decision on how to tell
  a phone from a browser; I left free-tier behaviour alone as instructed.
- **Unlimited AI for a subscriber has no ceiling on the server.** The app stops at 30 checks a day;
  a patched app would not. If you want a hard number, say so and it is a small change to the hook.
- **The `.Codex/live-restore-src` and `.Codex/photo-only-runtime` copies of `deploy-make-env.ps1`
  are not updated.** Neither is what a deploy uses today: both are older snapshots that name the
  retired IP, and the first is another session's worktree with uncommitted work in it.
- **The app does not call `/api/subscription/status` yet.** It still decides Pro from the RevenueCat
  SDK. Wiring it to the endpoint is a SnapWorth change.
- **No real Apple purchase was made.** The staging events were posted by me with the real header.
  RevenueCat's own delivery is proven only once step (c) is done and a sandbox purchase goes through.

## Files

New:
- `ING eBay AutoLister/Services/SubscriptionStore.cs`
- `ING eBay AutoLister/Services/RevenueCat.cs`
- `ING eBay AutoLister.Tests/SubscriptionStoreTests.cs`
- `ING eBay AutoLister.Tests/RevenueCatWebhookTests.cs`
- `ING eBay AutoLister.Tests/RevenueCatEndpointTests.cs`
- `deploy-add-revenuecat-env.ps1`
- `_reports/revenuecat-entitlements.md`

Changed:
- `ING eBay AutoLister/Program.cs`: two lines, `RevenueCat.AddSubscriptions(builder)` and `RevenueCat.MapSubscriptions(app)`
- `ING eBay AutoLister/Services/Csrf.cs`: the single exact-path exemption
- `ING eBay AutoLister/Services/AiQuota.cs`: subscribers join the unlimited hook
- `ING eBay AutoLister/Services/LiveCompsBudget.cs`: the Pro cap
- `ING eBay AutoLister.Tests/HostedEndpointAuditTests.cs`: anonymous endpoints 23 to 24; the CSRF test now asserts exactly one exemption, by exact match
- `deploy-make-env.ps1`: emits the two keys, prints lengths only, carries the drift warning

Commits: `63d7871` (table), `bb1aa66` (webhook, check, gates), `0309533` (deploy scripts), plus this report.

## Tests

`dotnet test`: 6,437 passed. The 95 new ones cover: header accepted bare and as Bearer; refused when
missing, wrong, near-miss or when no secret is configured; a signed-in session is not a substitute;
each event type; refund-style cancellation; grace period; unknown types and malformed bodies answered
200; wrong or missing entitlement; alias and original-id matching; one purchase, one account; account
id parsing; out-of-order and duplicate delivery; expiry to the second; backstop asked once, remembered,
failing safe, and not outranking a later webhook; status payload; AI gate allow and deny; live-lookup
cap raised and never lowered; CSRF pass limited to the one path; status closed to anonymous and to
other accounts; desktop maps and registers nothing.

## Staging smoke test (https://ingtest.5.222.78.231.sslip.io, 2026-12-22)

Deployed env values match `web-credentials.json` by sha256 prefix (nothing printed).

| Check | Result |
|---|---|
| `/health` | 200 |
| Anonymous `GET /api/setup/status` (closed by default) | 401 |
| Anonymous `GET /api/subscription/status` | 401 |
| `POST /api/auth/sign-out` with no CSRF token | 403 |
| Sign up, sign in, `/api/auth/me` returns a numeric `userId` | 16 |
| Status before any event (backstop asked RevenueCat: customer unknown) | `pro:false`, `status:none` |
| Webhook, no `Authorization` | 401 |
| Webhook, wrong `Authorization` | 401 |
| Webhook from the signed-in browser with a CSRF token, no secret | 401 |
| Webhook, real header, `INITIAL_PURCHASE` | 200 `Applied` |
| Status | `pro:true`, `status:active`, expires in 7 days, limits 30/300, features true |
| `CANCELLATION` | 200 `Applied`; status `pro:true`, `cancelled`, `willRenew:false` |
| `TEST` event | 200 `IgnoredType` |
| `EXPIRATION` | 200 `Applied` |
| Status | `pro:false`, `status:expired`, limits 3/30, features false |

What I changed on the server, all staging-side:
- new file `/etc/ing-listing-engine/staging-revenuecat.env` (root, 600) holding the two keys;
- `/opt/ing-listing-staging/docker-compose.yml` reads it as a second `env_file`
  (backup `docker-compose.yml.pre-revenuecat`);
- image tags `ing-listing-engine:rc-0309533` and `:staging` (previous staging kept as
  `:staging-pre-revenuecat`);
- one smoke account on the staging database (user 16, `rc-smoke-…@example.com`), now expired.

Staging rollback: `docker tag ing-listing-engine:staging-pre-revenuecat ing-listing-engine:staging && cd /opt/ing-listing-staging && docker compose up -d --force-recreate`.

## Owner-only steps

**(a) EAS.** Set `EXPO_PUBLIC_REVENUECAT_IOS_KEY=appl_pMIUYaaNzxGvQnyrxkIUCxrltIn` in the Production
and Development environments, then build the native app again.

**(b) RevenueCat dashboard, entitlement.** Create an entitlement whose identifier is exactly `pro`
(the existing one is `snapraisal_pro`; see "Three things" above). Attach the weekly (`3337`), monthly
(`33377`) and annual (`3737`) products to it, and make sure all three packages are in the
current/default offering.

**(c) RevenueCat dashboard, webhook.** Integrations, Webhooks, add
`https://app.inglisting.com/api/revenuecat/webhook`. Authorization header value: the value of
`revenuecat.webhook_auth` in `web-credentials.json`, pasted as it is (no `Bearer` prefix needed).
Send events for both production and sandbox. Do this after (d), or RevenueCat's first deliveries
meet a 403. To try it on staging first, point a webhook at
`https://ingtest.5.222.78.231.sslip.io/api/revenuecat/webhook` with the same header and press
"Send test event": expect 200.

**(d) Production cutover**, after reviewing staging. From the worktree `..\ING eBay AutoLister - RevenueCat`:

1. Add the two keys to production's `.env` (merge, with a backup; prints no value):
   ```
   pwsh -File deploy-add-revenuecat-env.ps1
   ```
   Not `deploy-make-env.ps1` + `deploy-push-env.sh`; see "Three things" above.
2. Promote the image staging has been running (already on the box), keeping a rollback tag:
   ```
   ssh -i ~/.ssh/ing_hetzner root@5.222.78.231 "docker tag ing-listing-engine:latest ing-listing-engine:pre-revenuecat && docker tag ing-listing-engine:rc-0309533 ing-listing-engine:latest && cd /opt/ing-listing-engine && docker compose up -d --force-recreate"
   ```
   First check that production has not moved past this branch's base since: if `hotfix/policies-hosted`
   has new commits, merge them in, rebuild and re-test rather than promoting this image.
3. Put the branch on the hosted line so the bots' next deploy keeps it:
   ```
   git -C "..\ING eBay AutoLister - PolicyHotfix" merge --ff-only feat/revenuecat-entitlements
   ```
4. Verify: `curl -s -o /dev/null -w "%{http_code}" -X POST https://app.inglisting.com/api/revenuecat/webhook`
   answers 401 (it answers 403 today), then "Send test event" from RevenueCat answers 200.
5. Rollback if needed:
   ```
   ssh -i ~/.ssh/ing_hetzner root@5.222.78.231 "docker tag ing-listing-engine:pre-revenuecat ing-listing-engine:latest && cd /opt/ing-listing-engine && docker compose up -d --force-recreate"
   ```
   The `subscriptions` table is additive; the older image ignores it.
