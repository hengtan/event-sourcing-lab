## What changed and why



## How it was verified

<!-- Name the commands you ran and what they printed. A skipped test is not a passing test: list every one that skipped and why. -->

- [ ] `dotnet build EventSourcingLab.sln -warnaserror` is clean, with no warning suppressed to get there
- [ ] `make test` is green, every skipped test is named above, and no test or assertion was loosened or deleted to make it pass
- [ ] A behaviour change has a test that fails when the production code is broken on purpose (say how you broke it)
- [ ] `make guardrails` passes, and `scripts/secret-scan.sh --staged` found nothing (no value from `.env` reached the diff)
- [ ] Contracts and the typed client were regenerated with `make openapi` and `make client`, and nothing changed by hand under `contracts/openapi/` or `clients/typescript/src/generated/`
- [ ] Both doc editions moved together: `docs/` and its English mirror, and the public page whose sources changed, acknowledged with `make docs-public-ack`
- [ ] Money rules from `AGENTS.md` still hold: amounts in minor units, every journal sums to zero, money writes take an `Idempotency-Key`, nothing is edited or deleted after the fact, every query filters by tenant
- [ ] No long dash in text or commits, and no co-author line
