# ES256 tokens, JWKS and key rotation

This page shows you how to turn on ES256 signing in Identity, have every service validate against the public key published in a JWKS, and swap the signing key without dropping a single live session. At the end you'll find the tests that prove each step and the gaps they leave open.

Portuguese version: [../ROTACAO-DE-CHAVES-JWT.md](../ROTACAO-DE-CHAVES-JWT.md).

## Why a shared key is a problem

Until now the access token was an HS256 JWT, and every service got the same `AUTH_SIGNING_KEY` to validate it. HMAC uses one key to sign and to verify, so any service that could check a token could also mint a customer or admin token. In other words, leaking the configuration of a read-only service was enough to impersonate anyone on the platform.

With ES256, the signer holds a P-256 private key that only Identity has, and validators hold the matching public key. A compromised service can still check tokens, but it can no longer forge a customer token.

## How it works

Identity keeps a key ring (`Es256KeyRing` in `src/BuildingBlocks/Lab.Auth/Es256KeyRing.cs`). One key is active and signs everything Identity issues, including the service tokens Identity uses itself, and its id goes in the JWT `kid` header. Every key in the ring, whether active, incoming or outgoing, is listed at `GET /.well-known/jwks.json` with `kty`, `crv`, `x`, `y`, `kid`, `use: sig` and `alg: ES256`. The private scalar `d` never leaves the process, and a test checks the published JSON for it.

The other services get `Auth:JwksUrl` and validate ES256 through an in-memory cache (`JwksKeyCache` in `src/BuildingBlocks/Lab.Auth/JwksKeyCache.cs`). Before validating, the service reads the `kid` from the header and asks the cache for that key. The cache refetches the JWKS in two cases: when its copy is older than `Auth:Jwks:CacheSeconds` (default 300) or when a token names a `kid` it doesn't know. It never fetches again sooner than `Auth:Jwks:MinRefreshSeconds` (default 30) after the previous attempt, though, so a flood of made-up `kid` values costs Identity at most one fetch per interval. Inside Identity itself, the cache reads the ring directly instead of going over HTTP.

The verification key is chosen by the algorithm the header declares. An ES256 token is only checked against the JWKS key with the same `kid`, and an HS256 token only against the shared key. That's why the classic algorithm confusion attack, where someone signs an HS256 token using the public key as the secret, never gets to meet that public key, and `alg: none` isn't on the accepted list at all.

The shared key hasn't gone away, because each service still mints its own service token (`ServiceTokenHandler`) with it. With ES256 on, however, an HS256 token only passes if every role it claims is on the `Auth:Es256:SharedKeyRoles` list, which holds just `service` by default. So a customer, operator or admin token signed with the shared key gets a 401, and so does a token that pairs `service` with another role, because the `role` claim accepts a list and a `["service", "admin"]` token would slip past a check that only looked for `service`.

The one exception compose turns on is the Ledger, where the list becomes `service,operator`. That's because `Lab.AgentTools` reads the Ledger with an operator token it signs itself with the shared key (`HttpLedgerReader`), and without the exception every agent tool would stop answering the moment ES256 went on. The list only takes `service` and `operator`, and a service refuses to start with anything else, so customer and admin tokens never come from the shared key. The trade-off is that, on the Ledger, whoever holds the shared key can still act as an operator.

If a JWKS fetch fails, the cache keeps the keys it already has and tries again after the minimum interval. If it has never fetched anything, it has no keys, and every ES256 token gets a 401.

## Configuration

Everything here is optional. Without these variables the lab behaves exactly as before, with HS256 everywhere.

| `.env` variable | Configuration key | Read by | What it does |
|---|---|---|---|
| `AUTH_ES256_KEYS` | `Auth:Es256:Keys` | Identity | Published keys as `kid:base64-pkcs8`, comma separated |
| `AUTH_ES256_ACTIVE_KID` | `Auth:Es256:ActiveKid` | Identity | The key that signs; empty means the first one |
| `AUTH_JWKS_URL` | `Auth:JwksUrl` | Every other service | JWKS address, `http://identity:8080/.well-known/jwks.json` in compose |
| | `Auth:Jwks:CacheSeconds` | All | How long a JWKS copy stays fresh (default 300) |
| | `Auth:Jwks:MinRefreshSeconds` | All | Minimum gap between fetches (default 30) |
| | `Auth:Es256:SharedKeyRoles` | Validators | Roles an HS256 token may carry once ES256 is on, only `service` and `operator` (default `service`; the Ledger uses `service,operator`) |

`make jwt-key` prints a ready-to-paste entry, `es-YYYYMMDDhhmm:base64`, holding a new P-256 key in PKCS#8. `make key` still generates the pepper and the other symmetric keys, and `AUTH_SIGNING_KEY` is still required. Turn both ends on together: a service with `AUTH_JWKS_URL` talking to an Identity without a ring would refuse every customer token, because that Identity would still sign HS256.

Identity refuses to start when a key isn't a PKCS#8 P-256 key, when a `kid` repeats or uses anything other than letters, digits, dot, dash and underscore, or when the active key isn't in the ring. Services also refuse to start when `Auth:JwksUrl` isn't an absolute http or https URL.

## Rotating without downtime

A rotation takes three Identity deployments, and none of them touches the other services.

1. Publish the next key. Append `new-kid:...` to `AUTH_ES256_KEYS` and leave `AUTH_ES256_ACTIVE_KID` alone. The new key shows up in the JWKS but doesn't sign anything yet. Wait at least `Auth:Jwks:CacheSeconds` so every validator holds a copy that includes it.
2. Switch signing. Point `AUTH_ES256_ACTIVE_KID` at the new `kid`. New tokens are signed with the new key from now on, while the old ones stay valid because the old key is still published. Even if you skip the wait in step 1, a validator that sees the new `kid` refetches the JWKS and accepts the token, as long as the minimum interval since its last fetch has passed.
3. Retire the old key. Once the longest-lived token it signed has expired, which is `Auth:SessionMinutes` plus the 30-second clock skew, remove the key from `AUTH_ES256_KEYS`. Validators stop accepting it when their copy expires, so within `Auth:Jwks:CacheSeconds`.

In an emergency, when the old key is compromised, do steps 2 and 3 at once. Tokens signed with it start getting 401s. Because the BFF refreshes and retries a call that got a 401 once, the console should carry on with a token from the new key, but that path has no test under rotation. The compromised key keeps working on each validator until that validator's copy expires.

## How it's proven

The unit tests live in `tests/Unit/Lab.BuildingBlocks.Tests/Es256JwksTests.cs`:

- The ring reads `kid:pkcs8` pairs, signs with the active `kid`, and rejects a malformed key, a key on another curve, a duplicate or invalid `kid`, and an active `kid` outside the ring.
- The JWKS publishes every key and no `d`, and JWKS parsing drops RSA keys, any `alg` other than ES256, any `use` other than `sig`, other curves, points of the wrong size and symmetric keys.
- An unknown `kid` forces a fetch that finds the new key, and a hundred made-up `kid` values in a row cost a single fetch within the minimum interval.
- A known `kid` is served from memory until the copy expires, after which a retired key disappears. A failed fetch keeps the cached keys, and a cache that never fetched anything validates nothing.

The integration tests in `tests/Integration/Lab.Identity.IntegrationTests/JwksRotationTests.cs` run Identity and Accounts in one process, with Accounts fetching the JWKS over HTTP from Identity's test server:

- Identity publishes the ring, signs with the active `kid`, validates its own tokens from the ring and still revokes on logout. Without a ring there is no JWKS and tokens stay HS256.
- During a rotation, no request gets a 401 for a live token while you publish and switch, and the switch doesn't trigger a new fetch because the key was already published. After retiring and letting the cache expire, the old key's token gets a 401 while the new key's token passes.
- When the publish step is skipped, the new `kid` triggers exactly one fetch and is accepted. A token from a key Identity never published gets a 401 and causes no extra fetch within the interval.
- A validator that never saw the retired key rejects a token signed with it, and so does Identity.
- HS256 signed with the public key (as JWKS JSON, DER and PEM), `alg: none`, and an HS256 customer token signed with the shared key all get a 401 from Accounts and from Identity, while an HS256 service token still passes.
- An HS256 token that pairs `service` with `admin`, `operator` or `customer` gets a 401. An HS256 operator token gets a 401 from a service on the default list and passes on one that admits `operator`, while admin and customer tokens are still refused there. A list with any role besides `service` and `operator` stops the service from starting.
- A bearer whose header isn't JSON gets a 401, not a 500, from both Accounts and Identity.

In `tests/Integration/Lab.AgentTools.IntegrationTests/Es256LedgerTests.cs`, the Ledger validates through a JWKS and `Lab.AgentTools` reads the trial balance from it. With `service,operator` the tool answers, and with the default list it returns an error, which is exactly the breakage the compose exception prevents.

Finally, `tests/Integration/Lab.Bff.IntegrationTests/RealIdentityTests.cs` runs the BFF flow against a real ES256 Identity: sign-up, login, `GET /me` through the proxy and logout all work, and the token the BFF holds carries `alg` ES256 and the configured `kid`.

## What is not proven yet

- Service tokens are still HS256 with the shared key, so whoever has that key can still mint a `service` token, which acts for any customer. ES256 closes direct forgery of customer tokens but not this path. Closing it needs Identity to issue service tokens, or each service to hold a key of its own.
- ES256 is opt-in and off by default in `infra/docker-compose.yml`. The `deploy/k8s` and `deploy/vps` manifests are unchanged, and the smoke test, the console e2e suite and the demo haven't run with ES256 on.
- Private keys live in environment variables rather than a vault or HSM, and there's no automatic or scheduled rotation: you run the three steps by hand.
- A failed fetch keeps the old keys with no deadline, so while the JWKS is unreachable, an already retired key keeps working on any validator that still has it cached. Nothing tests several Identity replicas, which must all get the same ring.
- The `/.well-known/jwks.json` endpoint is left out of the OpenAPI contract, `Lab.AgentTools` agent tokens are still HS256 with their own key, and the Keycloak path hasn't changed.
- Identity only issues customer tokens, so with ES256 on and no Keycloak nobody can get an operator or admin token that is accepted outside the Ledger. That includes `POST /agent-tokens` on `Lab.AgentTools`, `scripts/demo-product.sh` and every step that restocks as staff, since `PUT /stock/{sku}` only accepts `operator` or `admin`: `staff_token` in `scripts/demo.sh`, the smoke test, `restockAsStaff` in the console e2e suite and `clients/web/src/test/staff.ts` in the live tests. They all sign the staff token with the shared key, so with ES256 on Inventory answers them with 401 unless the checkout's `Auth:Es256:SharedKeyRoles` includes `operator`. None of them has been exercised with ES256 on.
- Nobody has measured the CPU cost of ECDSA verification against HMAC under load.
