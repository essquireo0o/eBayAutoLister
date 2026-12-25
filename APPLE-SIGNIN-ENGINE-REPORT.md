# Sign in with Apple: engine side

Branch `feat/apple-signin`, from `379035c`. Not merged, no image built, nothing deployed.

## Endpoint

`POST /api/auth/apple` (`HostedAuth.AppleApi`). Hosted build only; the desktop build answers 404.

- Anonymous, like sign-in and sign-up.
- Shares their per-IP budget: 20 requests per 5 minutes across all three endpoints.
- **Needs the CSRF token, exactly as sign-in does.** `GET /api/auth/csrf`, then send the token in
  `X-CSRF-Token` along with the `ing_csrf` cookie. It was not added to the machine-caller exemption: an
  endpoint that sets a session cookie without a token lets another site sign a visitor in to an account of
  its choosing. The Snapraisal app already does this for its other POSTs.

### Request

```json
{ "identityToken": "<Apple identity JWT>", "nonce": "<raw nonce, unhashed>", "name": "<optional>" }
```

The app gives Apple the **lowercase hex SHA-256** of the nonce (UTF-8) and gives this endpoint the raw nonce.

### Responses

| Status | Body | When |
|---|---|---|
| 200 | `{ "userId": 123, "email": "...", "name": "..." }` and the `ing_session` cookie | Token accepted. `email` and `name` can be `""`, never null. |
| 401 | `{ "error": "..." }` | Any token or nonce failure, including Apple's keys being unreachable |
| 403 | `{ "error": "..." }` | No or stale CSRF token (also sends `X-CSRF-Required: token`) |
| 403 | `{ "error": "..." }` | `Auth__SignUpCode` is set and this Apple user has no account yet |
| 429 | `{ "error": "..." }` and `Retry-After` | Rate limit |
| 400 | framework default | Body is not JSON, as on sign-in |

The 403, 429 and 400 rows are not in the shared contract. They are what sign-in and sign-up already do.

## Token check (`Services/AppleIdentity.cs`)

- RS256 only, whatever the token header says. The signature is checked before any claim is read.
- `iss` is `https://appleid.apple.com`, `aud` is `com.ingmining.snapraisal`, `exp` is in the future, `nonce`
  equals SHA-256 hex of the raw nonce (constant-time compare), `sub` is present.
- Apple's keys are cached for 24 hours. An unknown key id triggers a refetch, at most once every 10 seconds.
- The log records which check failed, never the token, nonce, subject or address.
- No new package.

## UserStore change

- New nullable `apple_sub` column with a unique index.
- `email`, `email_normalized` and `password_hash` are now nullable. SQLite cannot drop NOT NULL in place, so
  **the first start rebuilds the `users` table**, in one transaction. Ids and the id counter are kept, so a
  deleted account's id is never reused.
- `FindOrCreateByApple(sub, email, name)` finds or makes the account. Later sign-ins fill in a blank name or
  address and overwrite nothing.
- Form sign-up still requires a name, address and password.
- New Apple accounts trigger the same owner email and `signup_completed` event as form sign-ups.

### Apple accounts are never joined to password accounts

If Apple's address matches an existing password account, the person gets a **separate** account. Addresses on
password accounts were never verified, so joining them would let someone register a stranger's address with
their own password and wait for the stranger to arrive through Apple.

The effect: an existing seller who taps Sign in with Apple lands in a new, empty account, and a purchase bound
there does not reach the old one. The app should offer Apple only to people who are not signed in. Calling it
while signed in replaces the session.

## Before this ships

1. **Account deletion will not work for Apple accounts.** `feat/account-deletion` asks for the password, and
   these accounts have none. It needs another confirmation, such as a fresh Apple token. Apple also expects
   apps to revoke Sign in with Apple tokens on deletion, which nothing here does.
2. **Photo sync refuses an account with no address.** `SnapWorthCaptures` requires a non-empty matching
   `accountEmail`. The app should request the email scope; Apple then normally supplies an address or a relay.
3. **Back up the hosted database before the first start**, because of the table rebuild.
4. **Rolling back:** the previous image runs on the rebuilt table, but `/api/auth/me` would fail for an Apple
   account that has no address.
5. **Check whether `Auth__SignUpCode` is set on the live server.** If it is, no new Apple user can get in.

## Tests

- `dotnet build`: 0 errors, 1 warning (already there, in `PhotoDraftTests.cs`).
- Hosted configuration (`-p:Hosted=true`): compiles, 0 warnings.
- Full suite: **6,458 passed, 0 failed** (6,437 before, 21 new in `AppleSignInTests.cs`).
- Covered: account and session created; same `sub` gives the same `userId`; bad signature, wrong `aud`, wrong
  `iss`, expired and wrong nonce each 401 with no account and no session; key caching and rotation; CSRF; rate
  limit; no joining by address; migration of an old table.
- `HostedEndpointAuditTests` pins the number of anonymous endpoints; changed from 24 to 25 with the reason.
- One-off check, not kept as a test: the verifier fetched and parsed Apple's live keys.
- **Not tested:** a real token from a real iPhone. That needs the app build.
