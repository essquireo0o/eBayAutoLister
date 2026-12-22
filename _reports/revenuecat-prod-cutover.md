# RevenueCat production cutover: Snapraisal Pro is live on app.inglisting.com

2026-12-22, about 19:58 to 20:02 UTC. Follows `_reports/revenuecat-entitlements.md`, section (d).

**Production now runs the RevenueCat build. On the live server, a purchase event turned a real
account Pro and an expiry event took it away again: 27 of 27 checks passed. Nothing was rolled back.**

One step is left and only the owner can do it: add the webhook in the RevenueCat dashboard (last
section).

## What was promoted

| | |
|---|---|
| Server | 5.222.78.231 (where `app.inglisting.com` resolves) |
| Image now live | `ing-listing-engine:rc-0309533` = `:latest`, id `6da0220b607a`, the same image staging tested |
| Image it replaced | id `e330b003c733` (the bots' deploy of `3cd1a44`, 2026-12-21), kept as `:pre-revenuecat` |
| Source | `feat/revenuecat-entitlements` at `67352b0` (the code is `0309533`; the one commit after it is a report) |
| Container | `ing-listing-engine` recreated 19:58:49 UTC, healthy, 0 restarts, both `REVENUECAT_*` variables loaded |

Checks before promoting:
- `hotfix/policies-hosted` (`3cd1a44`) was still an ancestor of the branch, so the staging image was current.
- The live image was built one minute after `3cd1a44` was committed, so production had not moved past the branch's base.
- The hosted worktree was clean.

## What was changed

1. **Production `.env`**: `deploy-add-revenuecat-env.ps1` merged in `REVENUECAT_WEBHOOK_AUTH` and
   `REVENUECAT_SECRET_KEY`. Keys went from 29 to 31, and the other 29 lines are byte-identical to
   the backup. Mode 600, root, no carriage returns. Only lengths were printed (43 and 32).
2. **Image**: tagged and recreated with the command from section (d).
3. **Hosted line**: `hotfix/policies-hosted` fast-forwarded from `3cd1a44` to the branch. The
   fast-forward was accepted, so there was no merge commit and nothing to resolve. The bots' next
   deploy now builds from a line that contains the webhook.

## Live verification (https://app.inglisting.com)

Endpoints after the cutover:

| Check | Result |
|---|---|
| `POST /api/revenuecat/webhook`, no header | 401 (was 403 before) |
| `/health` | 200 |
| `/` | 200 |
| Anonymous `GET /api/subscription/status` | 401 |

Money path, with a throwaway account `rc-prodcheck-20261222200006@example.com`, user id **104**:

| Step | Result |
|---|---|
| Sign up, sign in, `/api/auth/me` | 200, 200, 200, `userId` 104 |
| Status before any event | `pro:false`, `status:none`, limits 3/30, features false |
| Webhook, no `Authorization` | 401 |
| Webhook, wrong `Authorization` | 401 |
| Webhook from the signed-in browser with a CSRF token, no secret | 401 |
| Status after the three refused posts | still `pro:false` |
| Webhook, real header, `INITIAL_PURCHASE` (product 3337, entitlement `pro`) | 200 `{"ok":true,"outcome":"Applied"}` |
| Status | `pro:true`, `status:active`, expires 2026-12-29, `willRenew:true`, limits 30/300, all three features true |
| Webhook, real header as `Bearer <value>`, `EXPIRATION` | 200 `{"ok":true,"outcome":"Applied"}` |
| Status | `pro:false`, `status:expired`, `willRenew:false`, limits 3/30, all three features false |
| Webhook, no header, again | 401 |
| Webhook, header one character off | 401 |
| `/health` | 200 |

The server log shows the same outcomes (`RevenueCat webhook: Applied type=EXPIRATION user=104`,
`refused: bad or missing Authorization header`) and carries neither the body nor the header.

**RevenueCat dashboard, read with the saved key (read-only):**
- Project `proj7b66f0e7` "Snapraisal" has entitlement `pro` with products `3337`, `33377`, `3737`.
- Offering `default` is current. Its weekly, monthly and annual packages sell `3337`, `33377` and
  `3737` on the App Store app.
- The older `snapraisal_pro` entitlement holds only Test Store products (`monthly`, `yearly`,
  `lifetime`). The `$rc_lifetime` package has only a Test Store product, so it sells nothing on the
  App Store.

## Clean-up

- The throwaway account was left in place, signed out, expired and labelled. Its name is
  "RC PRODCHECK throwaway (safe to delete)". I did not hand-delete rows from the live database.
- The `subscriptions` table has exactly one row: user 104, `expired`, environment `SANDBOX`. Rows
  that count as Pro: 0. No real user row was touched.
- The sign-up sent the usual owner notification. That send failed with the SMTP error already
  known (stale Gmail app password); it is not part of this change.

## What was not proven

- **No real Apple purchase was made.** The events were posted by me with the real header.
  RevenueCat's own delivery is proven only when the webhook below is added and a sandbox purchase
  goes through.
- **The REST backstop was not seen granting Pro.** It only asks RevenueCat when an account has no
  row, and no account has an active entitlement there yet. The key it uses does work: the dashboard
  read above used the same one.

## Rollback (all in place, none used)

```
ssh -i ~/.ssh/ing_hetzner root@5.222.78.231 "docker tag ing-listing-engine:pre-revenuecat ing-listing-engine:latest && cd /opt/ing-listing-engine && docker compose up -d --force-recreate"
```

- Image: `ing-listing-engine:pre-revenuecat` (`e330b003c733`). The bots' `:botnew` tag points at
  the same image today, but the next bot deploy will move it.
- `.env`: `/etc/ing-listing-engine/.env.pre-revenuecat-20261222195829`. Copy it back over `.env`
  before recreating.
- Hosted line: `git -C "..\ING eBay AutoLister - PolicyHotfix" reset --hard 3cd1a44`, after
  checking `git status` there. Nothing else has been committed on top.
- The `subscriptions` table is additive; the older image ignores it.

## The one remaining owner-only step

RevenueCat webhooks can only be set in the dashboard.

In RevenueCat, go to **Integrations, Webhooks** and add:
- URL: `https://app.inglisting.com/api/revenuecat/webhook`
- Authorization header value: the value of `revenuecat.webhook_auth` in `web-credentials.json`,
  pasted as it is (no `Bearer` prefix needed)
- Events: both production and sandbox

Then press "Send test event" and expect 200.

Until this is done, a real purchase still becomes Pro through the server's REST backstop, but not
in real time: the server asks RevenueCat the first time that account's status is read, at most once
every ten minutes per account. Renewals, cancellations and expiries arrive only when a paid period
runs out and the server asks again.
