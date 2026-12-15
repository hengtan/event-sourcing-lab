# Concurrency and parallelism: I/O bound versus CPU bound

This page shows you, with two examples that run in the lab and the tests that back them, when `async` helps and when it doesn't. In the first one, an FX quote waits on three remote providers at once and pays only for the slowest. In the second, Argon2id password hashing burns real CPU and memory, so Identity caps how many hashes run together instead of trusting `await` to save it.

Portuguese version: [../CONCORRENCIA-E-PARALELISMO.md](../CONCORRENCIA-E-PARALELISMO.md).

## Threads, context switches and what `await` gives back

A thread is a line of execution that the operating system schedules onto a core. When more threads are ready than there are cores, the OS takes turns: it saves one thread's registers and stack, loads another's and carries on. That context switch costs microseconds and, worse, cools down the CPU caches, which means a thousand threads fighting over eight cores get less useful work done than eight busy threads would.

ASP.NET Core serves requests from the .NET thread pool, which starts with one thread per core and only adds more gradually, when it notices the existing ones are stuck. So the scarce resource is the pool thread, and the question to ask about any piece of code is whether it needs a thread while it waits.

I/O bound work spends most of its time waiting on something else: a network reply, a disk read, a database. Awaiting an operation like that hands the thread back to the pool, and the OS signals when the data arrives. A thousand pending HTTP calls therefore don't hold a thousand threads, and independent calls can wait together with `Task.WhenAll`, so the total time becomes the slowest call rather than the sum.

CPU bound work has no waiting to give back. Computing a hash is one instruction after another, and a thread sits on a core from start to finish. Wrapping that work in `await Task.Run(...)` only changes which pool thread gets stuck, and starting more of it than you have cores just adds context switches. What protects the service is capping how many computations run at the same time and turning away the excess early.

## The I/O bound example: an FX quote from three providers

`GET /fx/quotes?from=USD&to=BRL&amountMinor=10000` on Transfers asks three simulated FX desks for a rate and returns the best one. The desks are `FakeFxProvider` (`src/BuildingBlocks/Lab.Providers/Fx`), which wait out an injected latency with `Task.Delay`, just like a socket read: no thread held, and cancellation honored.

`FxQuoteBroker` does the job in four steps:

1. It validates the currency pair and the amount before calling any provider, so bad input never costs a remote call.
2. It fires all three calls at once and awaits them with `Task.WhenAll`. Every call gets its own deadline (`Fx:PerProviderTimeoutMs`, 800 ms by default) linked to the request's cancellation, so a hung provider is cut off at its own deadline and a client that gives up cancels every call still in flight. The deadline applies to the wait itself, not only to the token, so even a provider that ignores cancellation stops holding up the quote once its time is up, and the broker cancels that call before moving on.
3. It labels each answer `quoted`, `timed_out`, `failed` or `not_quoted` and picks the highest rate among those that arrived. An unexpected exception from a provider counts as `failed` for that provider and doesn't bring the whole quote down. Ties go to the provider name in ordinal order, which keeps the result deterministic.
4. It converts the amount from source minor units to target minor units. The rate is a `long` scaled by 1,000,000 (`RateMicros`), and the math runs in `Int128`, rounding toward zero, so no `double` ever touches money. When the result, or the intermediate product on the way to it, doesn't fit, the quote is refused rather than overflowing. The `Int128` multiplication is checked, because without that an absurd rate from a provider would wrap around silently and come out as a negative amount.

A partial failure doesn't sink the quote, since a single answering provider is enough. The response lists how every provider did, which makes a slow or broken desk easy to spot. When nobody answers in time, you get a 503 with `Retry-After`, the same way the rest of the lab reports an unavailable dependency.

| Key | Default | What it does |
|---|---|---|
| `Fx__PerProviderTimeoutMs` | 800 | Each provider's deadline, counted from when it was called |
| `Fx__Providers__N__Name` | `alpha`, `bravo`, `charlie` | Name of each simulated desk |
| `Fx__Providers__N__LatencyMs` | 80, 150, 250 | Injected latency |
| `Fx__Providers__N__SpreadBps` | 40, 25, 10 | Spread under the mid rate, in basis points |
| `Fx__Providers__N__Behavior` | `Answer` | `Answer`, `Fail` (the provider returns 503) or `Hang` (it never answers) |

The desks' mid rates are a fixed table in `FxQuotes.MidRatesMicros`. They exist for the example and are not market rates.

## The CPU bound example: the Argon2id gate in Identity

Every sign-in and every sign-up computes an Argon2id hash, which with the default parameters fills 64 MiB over three passes. A sign-in for an unknown e-mail computes one too, against a dummy hash, so response time doesn't reveal which accounts exist. That work is CPU and memory from start to finish, so an unbounded burst of sign-ins does two bad things at once. It pins pool threads, and the pool responds by adding threads, which brings context switches and slows every other request in the process. It also adds 64 MiB per hash in flight, so 100 simultaneous sign-ins ask for 6.4 GiB.

`HashingGate` (`src/Services/Identity/Lab.Identity/HashingGate.cs`) wraps every Argon2id computation in `IdentityService`: the sign-up hash, the sign-in check, the dummy hash, the rehash of an outdated hash after a good sign-in and the new password's hash in a password reset. Here's how it behaves:

- A `SemaphoreSlim` holds `MaxConcurrent` slots. By default that's the smaller of the core count and the memory budget divided by one hash's memory (`PasswordHashing:Gate:MemoryBudgetMiB`, 512 MiB by default, which gives 8 slots at 64 MiB), and never less than one.
- A short queue lets up to `MaxQueued` callers (four times the slots by default) wait at most `QueueWaitMs` (2 s) for a slot. That wait is a real `await`, so a queued caller holds no thread.
- Anyone past the queue limit, or who waits past the deadline, gets `identity.hashing_saturated` right away, which becomes a 503 with `Retry-After` (`RetryAfterSeconds`, 1 s by default). Nothing changed, so repeating the same request is safe.
- A sign-in turned away by the gate doesn't count as a failed attempt, because the password was never checked. That way a burst can't lock anyone's account.
- In a password reset, the new password's hash goes through the gate before the token is spent. So when the gate turns it away, the answer is a 503 with `Retry-After`, the old password still works and the same link works on the next try.
- If the gate turns away only the rehash of an outdated hash, the sign-in goes through on the old hash and the upgrade waits for the next sign-in.

| Key | Default | What it does |
|---|---|---|
| `PasswordHashing__Gate__MemoryBudgetMiB` | 512 | Memory that concurrent hashes may add up to; it feeds the slot count |
| `PasswordHashing__Gate__MaxConcurrent` | computed | Pins the slot count and skips the computation |
| `PasswordHashing__Gate__MaxQueued` | 4 × slots | How many callers may wait for a slot |
| `PasswordHashing__Gate__QueueWaitMs` | 2000 | How long a caller may wait in the queue |
| `PasswordHashing__Gate__RetryAfterSeconds` | 1 | The `Retry-After` value on a refusal |

The per-address sign-in rate limit (10 per minute) still applies and runs first. It guards against one pushy client, while the gate guards the process against many legitimate clients arriving at once.

## A small measurement

The test `Benchmark_a_burst_of_real_argon2id_hashes_with_and_without_the_gate` computes 24 real Argon2id hashes at the OWASP minimum (19 MiB, two passes, one lane), first all at once with `Task.Run` and then behind a 3-slot gate (a 64 MiB budget), and prints what happened. Across three runs on an 8-core laptop that was busy with other jobs at the same time, the numbers were:

| Run | No gate | 3-slot gate |
|---|---|---|
| 1 | 1320 ms, 24 hashes in flight at peak, up to 456 MiB | 875 ms, 3 in flight at peak, up to 57 MiB |
| 2 | 819 ms, 24 at peak, up to 456 MiB | 618 ms, 3 at peak, up to 57 MiB |
| 3 | 856 ms, 24 at peak, up to 456 MiB | 803 ms, 3 at peak, up to 57 MiB |

Two things stand out. Without the gate, the pool reached 24 concurrent hashes on only 8 cores, which means it created threads beyond the core count and paid for the context switches, and the Argon2id memory in use grew eightfold. With the gate, the burst finished in the same time or less in these runs, using an eighth of the memory. The memory column is `hashes in flight × Argon2id memory`, not a reading of the process. Three runs on a shared machine are not a statistical benchmark, so the test asserts only the slot limit and prints the timings without comparing them.

## How it was proven

| What | Test |
|---|---|
| Providers of 200, 400 and 600 ms asked together take at least 580 ms and under 1 s, where the sum would be 1.2 s | `FxQuoteBrokerTests.Three_providers_asked_together_cost_about_the_slowest_one_not_the_sum` (unit) |
| The same providers awaited one by one take at least 1.18 s | `FxQuoteBrokerTests.The_same_providers_awaited_one_by_one_cost_the_sum` |
| The highest rate wins and the amount comes out in minor units (USD 100.00 at 5.4321 is BRL 543.21) | `FxQuoteBrokerTests` |
| A hung provider is cut at its deadline, the cancellation reaches it, and the others still answer | `FxQuoteBrokerTests` |
| A failing provider and one that doesn't quote the pair are recorded, and the best of the rest wins | `FxQuoteBrokerTests` |
| No answer in time is an `Unavailable` error with `RetryAfter`; a client that gives up cancels everything | `FxQuoteBrokerTests` |
| Conversion honors each currency's exponent (BRL, USD, JPY), rounds toward zero and refuses an overflow, including one where the intermediate product would exceed `Int128` | `FxQuoteBrokerTests` |
| A provider that ignores its cancellation token is cut at the deadline, and one that throws an unexpected exception, before or after its first `await`, becomes `failed` without bringing the quote down | `FxQuoteBrokerTests` |
| The endpoint, with a real Postgres, answers in about the slowest provider and picks the smallest spread | `FxQuoteTests` (integration) |
| Through the endpoint, a hung provider shows as `timed_out`, a failing one as `failed`, and the quote still comes back | `FxQuoteTests` |
| Through the endpoint, no answer is a 503 with `Retry-After`; the same currency twice or a zero amount is a 400; no token is a 401 | `FxQuoteTests` |
| Slots are the smaller of the cores and the memory budget per hash, with a floor of one | `HashingGateTests` (unit) |
| 32 calls through a 2-slot gate never have more than 2 in flight | `HashingGateTests` |
| With slots and queue full, the next caller is refused in under 1 s with `Retry-After` and its work never runs | `HashingGateTests` |
| A caller who waits past the deadline is refused; one who cancels while queued leaves the queue and never runs; work that throws gives its slot back | `HashingGateTests` |
| A sign-in refused by the gate counts no failed attempt and locks nothing; sign-up and unknown e-mails are refused too | `HashingGateTests` |
| A password reset refused by the gate keeps the old password, and the same link still works on the next try | `HashingGateTests` |
| 24 simultaneous sign-ins through a 1-slot gate with no queue: some 200, the rest 503 with `Retry-After: 2`, no 500, peak of 1 hash | `HashingGateTests` (Identity integration) |
| Configuration sizes the slots from the budget and rejects `MaxConcurrent` 0 | `HashingGateTests` (Identity integration) |

## What is not proven yet

- That the gate keeps the thread pool from starving under real load. No test measures the latency of other requests during a sign-in burst, or the pool's thread count, so that part is this page's reasoning rather than a measurement.
- The process's memory use. The measurement multiplies hashes in flight by the Argon2id memory and doesn't read actual memory or garbage collection.
- The effect of Argon2id lanes. With `Parallelism` above 1 the library may use more than one thread per hash, while the slot computation counts one core per hash. No test checks how many threads a hash uses.
- The path where the gate turns away only the rehash of an outdated hash and the sign-in goes through on the old hash. The code does that, but no test manages to fill the gate exactly between the check and the rehash, so this behavior has no test of its own.
- The gate is per process. With N replicas the total limit is N times one replica's, and nothing coordinates them.
- The FX providers are simulated. There is no real HTTP client, no retry, no per-provider breaker and no quote cache, and the rate table is fixed rather than a market feed. No transfer uses the quote either: it is a read only.
- The timing tests use the real clock and wide margins to survive a busy machine. They prove the shape (slowest versus sum), not an exact latency.
