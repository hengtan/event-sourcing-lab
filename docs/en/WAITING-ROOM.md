# Transfer waiting room

Portuguese original: [../SALA-DE-ESPERA.md](../SALA-DE-ESPERA.md)

This page shows you what happens to a transfer that arrives when the service is already at its limit, on payday or on Black Friday: instead of a bare 503, the caller gets a place in a line that is fair across tenants, watches its position and sends the transfer when its turn comes, with no risk of the money leaving twice. It ends with the tests that prove each part and what is still unproven.

## Where it starts from

Transfer admission ([LIMITES-E-DEGRADACAO.md](../LIMITES-E-DEGRADACAO.md)) counts the sagas in flight in Postgres and refuses a new transfer once the total passes `MaxInFlight` or the tenant passes `MaxInFlightPerTenant`. That refusal protects the runner, but it leaves the order to luck: whoever retries at the right second gets in, and whoever asked first may be left out. The waiting room keeps the same cap and only changes what happens above it.

## How it works for the caller

1. `POST /transfers` arrives while the service is full, or while people are already waiting. You get a **503** titled `transfer_queued`, with `Retry-After` and, in the body, `queueToken`, `position`, `queued`, `estimatedWaitSeconds` and `expiresAt`. Nothing was stored.
2. You poll `GET /transfers/waiting-room` with the `Queue-Token` header, every `pollAfterSeconds`. The answer tells you the `state` (`waiting`, `released` or `admitted`), your position, how many are in line and the estimated wait. Once the state turns `released`, it also carries `submitBefore`.
3. Once released, you send the same `POST /transfers` again, with the same `Idempotency-Key` and the `Queue-Token` header, before `submitBefore`. You get the usual 202.

An older client that knows nothing about the line still behaves correctly: it sees a 503 with `Retry-After` and retries with the same key. Because the place is bound to the tenant, the customer and the key, a retry without the token gets the same ticket and the same position back, and after release it gets in without the token at all.

## The token

The token is the ticket id and its expiry, followed by an HMAC-SHA256 over those two fields, the tenant and the customer (`QueueTokens`). The tenant and the customer only go into the signature, not into the token, so the token reveals nothing about who holds it and is worthless to anyone else. The format is not part of the contract, which means clients treat the token as an opaque string.

| Attempt | Answer |
|---|---|
| A made-up token, a tampered one or one with its expiry pushed forward | 403 `queue_token_invalid` |
| Another customer's or another tenant's token | 403 `queue_token_invalid` |
| A released token used with a different `Idempotency-Key` | 403 `queue_token_invalid` |
| An expired token, or a ticket that left the line | 410 `queue_token_expired` |
| A token still in line sent on `POST` | 503 `transfer_queued` with the current position, nothing starts |

The HMAC key comes from `Transfers:WaitingRoom:SigningKey` when it is set, with at least 32 bytes. Without it, the key is derived from `Auth:SigningKey` with a fixed label, so there is no new secret to hand out. Without either, for example in a `dotnet run` with no key at all, the key is random and lives exactly as long as the process and its line. That is why the Redis line requires one of the two keys and the service refuses to start without it: with a random key per replica, a token issued by one replica would be rejected by every other one.

## Fairness across tenants

The line uses weighted fair queuing. Each ticket gets a virtual finish time equal to the larger of the line's virtual clock and its tenant's last finish, plus a cost inversely proportional to the tenant's weight, and the line drains in order of that time. In practice, a tenant that sends a burst queues behind itself, while a tenant that arrives later lands near the front. The weight reuses the per-tenant write quota (`TenantQuota.RuleFor`, or the catalog's `WriteQuota`, or the default of 3,000), so a tenant with twice the quota gets twice the share of each batch.

One consequence is worth saying out loud: your position can go up. If a new tenant shows up with a single ticket, it moves ahead of whoever sits behind in another tenant's burst, and that is exactly what keeps one burst from starving everyone else.

## Releasing in batches

`WaitingRoomReleaser` runs every `ReleaseIntervalMs` (1 s by default) and releases at most `BatchSize` tickets (50), in fair order. First it works out what fits: the global cap minus the sagas in flight minus the slots already promised to released tickets that were not used yet, and the same per tenant. A tenant with no slot of its own is skipped and keeps its place, so it never blocks the ones behind it.

A released ticket holds its slot for `SubmitWindowSeconds` (60 s), and if nobody uses it the slot goes back. A ticket nobody polls for `IdleSeconds` (30 s) leaves the line, and every ticket expires after `MaxWaitSeconds` (30 min). The line holds up to `MaxQueued` tickets (5,000); past that, the old 503 `service_saturated` comes back.

The reserved slots are subtracted inside the release itself. The releaser asks Postgres how much fits counting only the sagas in flight, and the line takes off the slots it already promised in the same step that releases. In the in-memory line that step is the process lock; in the Redis line it is the Lua script, which Redis runs on its own. So every replica can run its own releaser, and two releasers firing at once never hand out the same free slot twice. The only slack is the short window between the Postgres read and the script, described under "What is still unproven".

While anyone is waiting, a caller without a token joins the line even if a slot is free, because getting in ahead of the people waiting would be jumping the queue. Reserved slots count as taken during admission, which is why a release never goes past the cap.

## Idempotency

The line does not replace the `Idempotency-Key`, which is still required on a `POST` with a token (without it, 400). The ticket is bound to the transfer id, which comes from the tenant, the customer and the key it was issued for ([MULTITENANCY.md](MULTITENANCY.md)). So a released token admits only that transfer, and repeating the same `POST` with the same token returns the original transfer with no new saga. A key that was already accepted never enters the line.

## A line in the process or a line in Redis

The line has two implementations behind one interface (`IWaitingRoom`), and neither the gate nor the releaser knows which one is running. Picking one is purely configuration: without `Transfers:WaitingRoom:Redis` the line lives in the process memory (`WaitingRoom`), and with it the line lives in Redis (`RedisWaitingRoom`), so every Transfers replica sees the same line.

The in-memory line is still the default, because Transfers runs as a single replica in Compose and on the VPS demo. With one replica it is exact, and a position check does not pay a Redis round trip right at the peak. With more than one replica it stops working, since a caller that polls another replica gets a 410.

### How the line is laid out in Redis

Each tenant has a sorted set of its waiting tickets, scored by the virtual finish time from fair queuing, and a global sorted set with the same members gives the position through `ZRANK`. A member is the zero-padded arrival number followed by the ticket id, so two tickets with the same finish time come out in arrival order, just as they do in memory. The ticket itself (tenant, customer, transfer, state, expiry, last poll) lives in a hash, and the virtual clock, each tenant's last finish time and the releases of the last minute have keys of their own.

Every operation is a Lua script: joining, polling, finding the ticket held for a transfer, claiming a released ticket, counting reserved slots, listing the tenants that wait, and releasing. Redis runs one script at a time, so a join on one replica never interleaves with a release on another, and the line has a single global order. Releasing does the fair queuing inside the script: it takes the head of every tenant that still has a free slot, picks the one with the lowest finish time, moves that tenant forward and repeats until the budget runs out.

The clock comes from the caller (the service's `TimeProvider`), not from Redis. That way both lines expire tickets by the same rules and the tests can move time forward. The price is that replicas with badly skewed clocks would disagree on when a ticket expired, which has not been tested. Every key sits under one hash tag (`{lab:transfers:waiting-room}` by default), so the scripts can also run on a Redis Cluster, although that has not been tested either.

The token did not change. It is still verified without state, and the ticket it points to now lives in Redis. Nothing from the token goes into Redis: only the ticket id, which is worthless on its own without the signature.

### When Redis goes down

The line holds neither money nor the source of truth for capacity. Capacity still comes from Postgres (sagas in flight), and the exactly-once guarantee still comes from the saga id. So the line fails open to the cap that was already there: if Redis does not answer within 1 s, the gate goes back to deciding by the Postgres cap alone, with the 503 `service_saturated` above it, and a breaker stops calling Redis for the next 5 s. That is how the service behaved before the waiting room existed, and it is never weaker than that. The position check answers 503 `service_saturated` while Redis is down, and the releaser just logs a warning and tries again.

Losing the line costs only the positions, never a transfer. The token keeps a valid signature, the ticket no longer exists, and the caller gets a 410 and joins again. The same is true for the in-memory line when the process restarts. In Compose, Redis runs with `allkeys-lru` and 128 MB, which means that under memory pressure it can evict only some of the line's keys, and that is worse than losing all of them. A ticket whose hash disappeared would stay stuck in the sorted sets, and the first version of the release spun on it forever, freezing the whole Redis with a script that not even `SCRIPT KILL` can stop. The release now removes from the head of each tenant any member that is not a live waiting ticket, puts the first 100 tickets of the global line back into the tenant set and into their tenant's sorted set, and a waiting ticket that lost its place in the global line counts as expired. Even so, the shared line belongs on a Redis that does not evict these keys, such as `noeviction` or `volatile-lru`, since none of the line's keys has a TTL.

## Console

When `POST` answers `transfer_queued`, the transfer review sheet shows a "You are in line" panel (`data-testid="transfer-queue"`) with the position and the wait in an `aria-live="polite"` region, and disables the confirm button. The console polls at the interval the server asks for and, once released, resends on its own with the same key and the `Queue-Token`. "Leave the line" stops the polling and says nothing was sent; the server drops the ticket after `IdleSeconds` without a poll. An expired or refused token clears the panel and explains how to get back in line. The text exists in Portuguese and English.

The BFF forwards the `Queue-Token` header to the services (`ProxyRules.ForwardedRequestHeaders`).

## Configuration

| Key | Default | Compose |
|---|---|---|
| `Transfers:WaitingRoom:Enabled` | `false` | `true` (`TRANSFERS_WAITING_ROOM_ENABLED`) |
| `Transfers:WaitingRoom:BatchSize` | 50 | 50 (`TRANSFERS_WAITING_ROOM_BATCH`) |
| `Transfers:WaitingRoom:ReleaseIntervalMs` | 1000 | |
| `Transfers:WaitingRoom:SubmitWindowSeconds` | 60 | |
| `Transfers:WaitingRoom:MaxWaitSeconds` | 1800 | |
| `Transfers:WaitingRoom:IdleSeconds` | 30 | |
| `Transfers:WaitingRoom:MaxQueued` | 5000 | |
| `Transfers:WaitingRoom:PollSeconds` | 2 | |
| `Transfers:WaitingRoom:SigningKey` | derived from `Auth:SigningKey` | |
| `Transfers:WaitingRoom:Redis` | empty: line in memory | empty (`TRANSFERS_WAITING_ROOM_REDIS`) |
| `Transfers:WaitingRoom:RedisPrefix` | `lab:transfers:waiting-room` | |

Turned off, admission goes back to the old 503 `service_saturated`. The VPS demo does not turn the waiting room on.

## What proves each part

| Behavior | Test |
|---|---|
| One tenant's burst does not starve another; two tenants bursting together come out alternately, each in its own arrival order | `WaitingRoomTests.A_burst_from_one_tenant_does_not_starve_a_tenant_that_arrives_later`, `Two_tenants_bursting_together_are_released_alternately_and_each_in_its_own_arrival_order` |
| Weight from the write quota; a tenant at its own cap does not block the others | `A_tenant_with_twice_the_write_quota_gets_twice_the_share_of_each_batch`, `A_tenant_at_its_own_cap_keeps_its_place_and_does_not_block_the_tenants_behind_it` |
| A batch never goes past the cap, counting reserved slots | `Released_slots_count_as_taken_so_the_release_never_goes_past_the_cap` |
| A forged, tampered, other-customer, other-tenant, other-key or expired token is refused | `A_token_reads_back_only_for_the_same_tenant_and_customer_and_only_before_it_expires`, `A_token_whose_expiry_was_pushed_forward_no_longer_matches_its_signature`, `Garbage_is_an_invalid_token_and_never_throws`, `A_released_token_admits_only_its_own_transfer_for_its_own_customer_and_tenant`, `An_expired_token_is_refused_with_410_and_the_status_endpoint_agrees` |
| Nobody jumps the line, with or without a token | `A_waiting_token_cannot_skip_the_line_and_a_newcomer_cannot_pass_the_people_waiting` |
| An idle ticket leaves and an unused slot goes back | `A_ticket_nobody_polls_leaves_the_line_and_a_released_slot_nobody_uses_returns` |
| End to end against real Postgres: the line, the position, 400 without a key, 403 with another key, release when the first saga finishes, a single saga and the exact balance | `TransferWaitingRoomTests.At_capacity_a_transfer_waits_in_line_cannot_skip_it_and_once_released_starts_exactly_once` |
| Two replicas, each with its own connection, joining Redis at the same time form one global order that both see the same way, and releasing alternately from either follows that order | `RedisWaitingRoomTests.Joins_racing_on_two_replicas_land_in_one_global_order_that_both_replicas_see_the_same_way` |
| Fairness across tenants that join through different replicas, with weights | `Two_tenants_bursting_through_different_replicas_are_released_alternately_and_each_in_its_own_arrival_order`, `A_tenant_with_twice_the_weight_gets_twice_the_share_even_when_the_tenants_join_on_different_replicas` |
| Releasers firing at once on both replicas never go past the free slots or release the same ticket twice | `Releasers_running_at_once_on_both_replicas_never_hand_out_more_than_the_free_slots` |
| A token issued on one replica works on the other and cannot be replayed for another transfer, customer or tenant; once expired, 410 | `A_token_issued_on_one_replica_is_honoured_on_the_other_and_cannot_be_replayed_for_anything_else` |
| An idle ticket and an unused release expire for both replicas, and the slot goes back | `Idle_tickets_and_unused_releases_expire_for_both_replicas_and_the_slot_returns` |
| Redis does not hold the token | `What_redis_holds_carries_no_token_and_lives_under_one_hash_tag` |
| Evicted keys never hang the release: a ticket without its hash leaves the head, and a lost tenant set or tenant sorted set is rebuilt from the global line | `Keys_lost_to_eviction_never_hang_the_release_and_the_line_heals_around_them` |
| The ticket held for a transfer belongs to the tenant and customer that joined with it, even when another caller sends the same id | `The_ticket_held_for_a_transfer_belongs_to_its_tenant_and_customer_even_when_another_caller_sends_the_same_id` |
| Two Transfers hosts on the same Postgres and the same Redis: the line joined through one and polled through the other, shared positions, submission through the first and a repeat through the second, a single saga and the exact balance | `TransferWaitingRoomTests.Two_replicas_on_one_redis_share_the_line_so_a_token_from_one_is_polled_and_used_on_the_other` |
| With Redis down, admission goes back to the Postgres cap and never lets more in; the Redis line requires a shared token key; the in-memory line subtracts its own reservations | `SharedWaitingRoomTests` |
| Console: position in a live region, resend with the same key and the token, leaving the line, an expired token, English | `WaitingRoom.test.tsx` (Vitest), `e2e/waiting-room.spec.ts` (Playwright, with the line's answers stubbed on the route and the rest of the stack real) |
| The contract publishes the route and the typed client smoke calls it | `contracts/openapi/transfers.json`, `clients/typescript/src/smoke.ts` (`getWaitingRoomTicket` with a fake token answers 403) |

## What is still unproven

- No load test has gone through the line. The wait estimate comes from the release rate of the last minute and has not been compared with real waits.
- The cost of a poll grows with the size of the line, since the position is recomputed by walking the line after it changes. That has not been measured at the 5,000 ticket cap.
- The Redis line was proven with two instances inside one test process, each with its own connection, and with two Transfers hosts, against a single Redis. It has not run with replicas on different machines, with skewed clocks, on a Redis Cluster or through a Redis failover.
- Nothing compares the latency of a position check against Redis with the in-memory line, and the cost of the release script with thousands of tickets and many tenants has not been measured.
- A Redis outage was proven with an address that refuses connections. A slow Redis that answers close to the 1 s limit has not been tested.
- The direct path, with no line, keeps the race it always had: two replicas can read the same count of sagas in flight and both admit, going slightly past the cap.
- Releasing has a short window of its own, which already existed with a single replica. The releaser reads Postgres before it runs the script, and a ticket claimed in between leaves the reserved slots before its saga shows up in Postgres, so for a moment it is counted nowhere. A batch can then go past the cap by up to the number of claims in flight. The test with concurrent releasers uses a fixed number of free slots and does not cover that window.
- Recovery from evicted keys was proven by deleting keys by hand. A real eviction under memory pressure has not been reproduced, and an orphaned ticket beyond the first 100 of the line is only cleaned once it reaches the front.
- The console end-to-end test stubs the line's answers on the browser route; the real line is proven by the service integration test, not through the browser.
- The waiting room covers `POST /transfers` only. Every other write keeps the 503 and the 429 it had before.
