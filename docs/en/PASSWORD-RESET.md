# Password reset and pending account cleanup

This page shows you how a customer who forgot their password gets back in without anyone learning which e-mails are registered, why changing the password signs out every open session, and how accounts that were never confirmed leave the database and free their e-mail. Each guarantee points to the test that proves it, and the end of the page lists what is not proven yet.

Portuguese version: [../RECUPERACAO-DE-SENHA.md](../RECUPERACAO-DE-SENHA.md). For the wider picture, read [AUTH-AND-SECURITY.md](AUTH-AND-SECURITY.md).

## The flow

A reset takes two calls, and neither needs a session:

1. `POST /customers/password-reset` takes `{ "email": "..." }` and always answers `202` with the same body the sign-up uses. When the address has an active account, Identity creates a token, stores its hash and mails a link of the form `{Auth:ConsoleUrl}/#/reset-password?token=...`. When the address is unknown or the account is still pending, nothing is sent, yet the answer is identical.
2. `POST /customers/password-reset/confirm` takes `{ "token": "...", "newPassword": "..." }`, spends the token and stores the new password. It answers `204`, and right after that the owner gets a notice that the password changed and every session was signed out.

Pending accounts are left out on purpose. Sign-in already treats them as if they did not exist, and someone who forgot the password of an account they never confirmed can simply sign up again, because the next sign-up replaces the pending password and sends a fresh confirmation link.

The token rides in the URL fragment, just like the confirmation token, because browsers never send the fragment to a server or a proxy. The web console doesn't have the screen that reads it yet, so today you exercise the flow through the API, the tests and Mailpit.

## The token

The reset token follows the confirmation token rules, so it reuses the same code:

- It's 256 bits from a cryptographic generator, in base64url, and only its SHA-256 reaches the database (in Mongo, the `password_resets` collection, with a unique index on the hash and a TTL index on the expiry). Reading the database is not enough to reset anyone's password.
- It lives for `Auth:PasswordResetMinutes`, 30 minutes by default and accepted from 5 to 120. The window is short because, unlike a confirmation link, this token opens an account that may already hold money.
- Spending it is a single atomic swap (`findOneAndUpdate` in Mongo, compare-and-swap in memory), which means sixteen simultaneous requests with the same token have exactly one winner.
- A new request deletes the account's earlier tokens, and a successful reset deletes whatever is left.
- Unknown, expired, used, oversized and confirmation tokens all get the same answer, `400 identity.invalid_reset_token`. Since the two kinds live in separate collections, a confirmation token never resets a password and a reset token never confirms an e-mail.
- The new password is checked before the token is spent, so someone who types a short password gets `400 identity.weak_password` and can try again with the same link.

## Why the answer doesn't reveal who has an account

The reset request is the textbook enumeration endpoint: if it says "e-mail not found", anyone can learn who your customers are. That's why Identity answers `202` with the same body for an active account, a pending one and an unknown address, and the HTTP test compares the bodies byte for byte.

Timing has to match too. For an existing account, the service deletes the old tokens, stores the new one and hands the e-mail to the queue, which delivers it off the request path. For an unknown address, it makes the same number of database round trips (an empty delete and an empty read). The test follows the sign-up timing test: it alternates known and unknown addresses, takes the median of nine samples on each side and requires the ratio to stay between 0.4 and 2.5.

The per-address cap can't become an oracle either. It counts every address, whether or not it exists, so a stranger's fourth request in the same hour gets the same `429 identity.password_reset_rate_limited` the owner's would.

## Rate limits

There are two layers, one per address and one per IP:

- Per address, `Auth:PasswordResetMaxPerHour` (default 3, accepted from 1 to 100) caps how many requests one e-mail can receive per hour, which stops anyone from using Identity to flood a victim's inbox. Past the cap, the answer is `429` with `Retry-After` in seconds.
- Per IP, `RateLimit:PasswordResetRequest` (default 3 per 60 s) guards the request and `RateLimit:PasswordReset` (default 10 per 60 s) guards the confirmation. The second one makes brute forcing a token hopeless, although 256 bits already do that on their own.

The IP comes from the same `ClientAddress` the other limits use, so only a trusted proxy can report the real client address through `X-Forwarded-For`.

## What the reset takes down

People usually reset a password because they suspect someone else has it, so changing the password while leaving sessions alive would fix nothing. The reset therefore ends everything, in this order:

1. It stores the new password, clears the failure counter, lifts any lockout and sets `PasswordChangedAt` to the moment of the change.
2. It deletes every refresh token of the customer, across all families, used or not.
3. It puts the `jti` of every access token that hasn't expired yet on the shared revocation list (`ITokenRevocationStore`).
4. It mails the password changed notice.

Step 3 has to know which access tokens exist, and services validate the JWT without asking Identity. So Identity now writes down the `jti` and the expiry of every access token it issues, at login and at refresh, in a collection of its own (`issued_access_tokens`, with a TTL index on the expiry and never the token itself). The reset reads only the customer's live tokens and revokes each one. Any service that shares the list, such as Accounts, then refuses the old token, and the BFF, after a 401 and a refused refresh, deletes the browser session on the next call.

The second factor stays on after a reset. The reset proves that the person controls the inbox, not that they hold the phone, so signing in with the new password still asks for the TOTP code.

## The races the reset closes

A password change competes with other writes, and three cases are handled on purpose.

The first one is the stale write. Login, the failure counter and TOTP all write the whole customer document. If one of them read the customer before the reset and writes after it, it would bring the old hash back. To stop that, `SaveAsync` only replaces the document when the stored `PasswordChangedAt` equals the one in the copy it was given; a copy read before the reset carries the old value, so the write is dropped. The reset itself goes through `ChangePasswordAsync`, which requires the previous value, so two simultaneous resets can't trample each other. It also writes only the password fields (hash, failure counter, lockout and `PasswordChangedAt`) instead of the whole document, which means a second factor turned on while the reset was running survives it rather than being silently switched off.

The second one is a refresh that lands in the middle of the reset. Refresh now issues the new pair first and reads the customer afterwards. If that read happens after the reset, it sees a `PasswordChangedAt` at or after the moment the presented token was issued, and it undoes what it just issued by deleting the family and revoking the new access token. If the read happens before the reset, the issuing happened before it too, and the reset's sweep, which runs after the password is stored, finds and deletes it. A tie counts as before the reset, so when in doubt the service refuses.

The third one is a sign-in with the old password in the middle of the reset. Login also reads the customer again after issuing the session and, if `PasswordChangedAt` moved since the password check, it undoes the session and answers the usual `401 identity.invalid_credentials`. The reasoning matches the refresh case.

## Cleaning up pending accounts

An account starts pending and only becomes active once its owner opens the confirmation link. Before this change, an account that was never confirmed stayed in the database forever. Now each pending account carries `PendingSince`, set at sign-up and renewed when the owner signs up again or asks for another link, and a background service (`PendingAccountSweeper`) deletes the ones past the limit.

- The limit is `Auth:PendingAccountDays`, 7 by default and accepted from 1 to 365. Identity refuses to start unless that limit is longer than `Auth:EmailConfirmationHours`. Because every confirmation link renews `PendingSince`, this guarantees that a deleted account never holds a link that would still work.
- The sweep runs at startup and then every `Auth:PendingCleanupMinutes` (default 60, accepted from 1 to 1440). A failure is logged without any e-mail or personal data, and the next tick tries again.
- The delete filters on `Pending = true` and an old `PendingSince` inside the `DeleteMany` itself, so an account confirmed or renewed between the read and the delete stays. Several replicas can run the sweep at the same time without conflict.
- Deleting the account frees the unique e-mail index, and the next sign-up with that address creates a new account, with a new id, that confirms normally.
- A pending account created before the field existed gets `PendingSince` set to the time of the first sweep that sees it and starts aging from there, instead of disappearing by surprise.
- A renewal read before a confirmation can't undo it. Signing up again and asking for another link both rewrite the pending account, so `SaveAsync` refuses to let a copy that is still pending replace an account that is already confirmed. Without that guard, a resend racing the confirmation would turn the account pending again and hand it to the sweep.
- A confirmation that arrives after the delete doesn't bring the account back, because writing a customer that no longer exists does nothing: a test proves it in memory, and in Mongo the write is a `ReplaceOne` without `upsert`.

In Mongo, `PendingSince` and `PasswordChangedAt` are stored as ISO 8601 text, which is the lab's convention for `DateTimeOffset`. Text comparison only orders them correctly because the service always writes UTC, and the test against a real Mongo covers a cutoff with fractions of a second.

## Configuration

| Key | Default | Range | What it controls |
|---|---|---|---|
| `Auth:PasswordResetMinutes` | 30 | 5 to 120 | How long a reset link works |
| `Auth:PasswordResetMaxPerHour` | 3 | 1 to 100 | Requests per address per hour |
| `RateLimit:PasswordResetRequest` | 3 per 60 s | | Requests per IP. In Compose, `RATE_LIMIT_PASSWORD_RESET_REQUEST_PERMIT` |
| `RateLimit:PasswordReset` | 10 per 60 s | | Confirmations per IP. In Compose, `RATE_LIMIT_PASSWORD_RESET_PERMIT` |
| `Auth:PendingAccountDays` | 7 | 1 to 365, longer than the confirmation window | Maximum age of a pending account |
| `Auth:PendingCleanupMinutes` | 60 | 1 to 1440 | How often the sweep runs |

## The tests

- `tests/Unit/Lab.Identity.Tests/PasswordResetTests.cs` covers the opaque 256-bit token with only its hash stored, the link in the fragment, one answer for active, unknown and pending addresses, single use, expiry to the second, one answer for invalid, expired, used and confirmation tokens, a weak password that doesn't spend the token, a new request that kills the previous link, sixteen simultaneous resets with one winner, revocation of every family and every live access token of the right account only, an old refresh token refused even if the sweep missed it, the stale write being dropped, a reset that keeps a second factor enabled while it ran, a sign-in with the old password and a refresh that cross the reset midway and get undone (the store itself fires the reset between issuing and the second read), a lifted lockout with TOTP kept, a per-address cap that treats strangers the same, mails in the bank's language, and a failing mail provider that never changes the answer.
- The same file, in `PendingAccountCleanupTests`, proves that an old pending account goes away and frees its e-mail, that young and confirmed accounts stay, that signing up again or asking for another link restarts the clock, that a legacy account without the field starts aging at the first sweep, that a renewal read before the confirmation can't make the account pending again, and that a late confirmation brings nothing back.
- `tests/Integration/Lab.Identity.IntegrationTests/PasswordResetHttpTests.cs`, over HTTP: the whole path, with the old access token refused by Identity and by Accounts through the shared list, both refresh tokens refused and the new password signing in; the same `202` and the same body for all three kinds of address; the token surviving a weak password; the per-address `429` with `Retry-After`, identical for the owner and a stranger; and the per-IP limit on both endpoints, with another IP still getting through. In `PendingAccountSweepHttpTests`, the background service registered in the host, an old account deleted that then signs up and confirms again, the sweep at startup and on every tick, and the configuration checks. The timing test lives in `TimingParityTests.cs`, in the `TimingParity` category, which runs in a CI step of its own and in `make test-timing`, with no other test project competing for the CPU.
- `tests/Integration/Lab.Identity.IntegrationTests/MongoPasswordResetTests.cs`, against a real Mongo: the full flow over HTTP, an empty token collection after use, the TTL indexes, an access token collection that never holds the token itself, a stale write dropped on a legacy document without the field, a reset that leaves the TOTP fields alone, a stale pending copy that can't undo a confirmation, and the sweep with a sub-second cutoff, legacy backfill and a freed e-mail.
- `tests/Integration/Lab.Bff.IntegrationTests/RealIdentityTests.cs`: after a reset, the browser session the BFF holds answers 401 on the next call and is gone from the store.

## What is not proven yet

- The console screen that reads `#/reset-password?token=` doesn't exist, so the link in the e-mail points to a route the web console doesn't handle yet.
- Timing parity was measured only with the in-memory stores. With Mongo both paths make the same number of round trips, but a write costs more than a read, and nobody has measured that gap.
- Closing the races relies on reads that see earlier writes on the same Mongo node and on a single clock. With several Identity replicas and skewed clocks, comparing the token issue time with `PasswordChangedAt` can be off by that skew, and that is not tested.
- A TOTP confirmation whose copy was read before a reset is dropped like any other stale write, yet the call still answers success. The user is told the second factor is on when it isn't, and no test covers that window.
- The races are proven by tests that simulate the stale write, the interleaving and the token that slipped past the sweep, not by truly concurrent runs against Mongo.
- Revoking access tokens only reaches services that share the revocation list. A service with a list of its own keeps accepting the old token until it expires, at most `Auth:SessionMinutes` later.
- Access tokens issued before this change aren't in `issued_access_tokens`, so they stay valid until they expire.
- The per-address cap and the per-IP limit live in process memory, which means each replica counts on its own.
- A 30-minute token that leaks from the inbox (a compromised mailbox, automatic forwarding) opens the account. There's no extra check, such as asking for the TOTP code during the reset itself.
- No real SMTP provider has been tested, only Mailpit and the fake provider.
