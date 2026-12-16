# CI pipeline: build once, promote by digest

Read this page to see what each job in `.github/workflows/ci.yml` does and why it exists, how long the pipeline takes, and how it is designed so that the image that passed the tests is exactly the image the VPS runs. It also covers what happens on a pull request from a fork, the script that stops CI from silently dropping tests, and the emergency path that builds on the VPS itself.

Portuguese original: [../PIPELINE-DE-CI.md](../PIPELINE-DE-CI.md)

## What has run and what is only written

Part of the pipeline only fires on a push to `main`, a `v*` tag, a pull request from a fork or a manual deploy, and none of those has happened since it was written. So it helps to keep what has been proven apart from what is still waiting for its first run:

| Part | Status |
|---|---|
| `images`, the stack jobs pulling by digest and `docs-image` against the `study` image | has run on pull requests from this repository, with the digests checked in the logs |
| `promote` (the `main` tag and `release.json`) | written, not yet run: it only fires on a push to `main` |
| Version tags through `images.yml` | written, not yet run: it only fires on a `v*` tag |
| The fork pull request path | written, not yet run: no fork has opened a pull request |
| The VPS deploy by digest (`scripts/deploy-vps.sh`) | written, not yet run against the server |

When each of these runs for the first time, this table changes along with the number of the run that proves it.

## The job graph

```text
images ──────────────┬─> contracts-and-front ─┐
                     ├─> e2e (3 shards) ──────┤
                     ├─> onboarding ──────────┤
                     ├─> docs-live ───────────┤
                     └─> docs-image ──────────┤
checks ───────────────────────────────────────┤
build-and-unit ───────────────────────────────┼─> promote (push to main only)
integration (3 groups) ───────────────────────┘
```

| Job | Why it exists | Waits for |
|---|---|---|
| `images` | Builds the 16 service images, the public docs site (`docs`) and the study edition (`study`) in a single `docker buildx bake` run, pushes them to GHCR tagged `sha-<commit>` and publishes the name to digest map | nothing |
| `checks` | Secret scan, the test coverage guard, the demo seed, visual docs, alert and SLO rules, Kubernetes and KEDA manifests, Bicep and the docs portal build | nothing |
| `build-and-unit` | Builds the solution with warnings as errors, replays the corpus against the approved files, runs the unit tests and then the timing parity tests alone on the runner | nothing |
| `integration` | Three groups of integration tests against real infrastructure (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO and, in one group, Keycloak), with no service image, except the Service Bus simulator (see the exception below) | nothing |
| `contracts-and-front` | OpenAPI contracts up to date, the typed client, the front and the short session e2e against the running services | `images` |
| `e2e` | The browser end to end suite with accessibility checks, dealt out to three stacks | `images` |
| `onboarding` | Runs `make lab` on a fresh checkout, with no `.env`, no `node_modules` and no container, until each of the three seeded customers signs in through the console; records the time in the run summary and runs it again to show nothing changes (see "Onboarding in one command") | `images` |
| `docs-live` | The docs portal against the services (Schemathesis, examples, snippets, Try it) | `images` |
| `docs-image` | Serves the `study` image the VPS runs at `/estudo` and runs the navigation, language switch, security policy and axe tests on it; it also serves the `docs` image and checks the routes the VPS health check uses | `images` |
| `promote` | Only on a push to `main`, after every other job passed: tags each tested digest as `main` and writes `release.json` | all of them |

Only the jobs that need the services wait for `images`. The infrastructure-only jobs (`checks`, `build-and-unit` and the integration matrix) start right away, so the wall time is the `images` job plus the slowest stack job.

## Build once

Before this change, every stack job (`contracts-and-front`, the three `e2e` shards and `docs-live`) built the 12 service images on its own. In run 49672632812 on `main`, the `lab-stack` step that builds the images, boots the infrastructure and waits for every service took 115 to 145 s in each of those jobs; in run 49679478785, pulling by digest, the same step took 58 to 73 s. That was five identical builds of the same commit, and the VPS did a sixth.

Now `docker-bake.hcl` at the repository root describes every image. The 16 service targets come from the same `src/Services/Dockerfile`, whose build stage compiles the hosts in `Services.slnf` once, so the bake compiles once and each target copies its own output. `docs` comes from `docs-public/Dockerfile`, and `study` comes from `docs-site/Dockerfile` with the same arguments the VPS uses (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). Every image carries the OCI labels `org.opencontainers.image.source` and `org.opencontainers.image.revision`.

The cache lives in the GitHub Actions cache (`type=gha`). The compile stage goes into a `services` scope that only one target writes, so the 16 targets don't race on the same index, and each docs site has its own scope. A commit that doesn't touch `src/` reuses the whole compile.

The job ends with `images.json`, which maps each name to `ghcr.io/<owner>/<repo>/<name>@sha256:<digest>`. You get it as the job output, as the `images` artifact and in the run summary, and the job checks that the map has one entry for every bake target.

There is one exception, and it is deliberate. The checkout integration group still builds `fakeservicebus` on its own runner, while `images` also builds and pushes it. GitHub Actions only accepts `needs` on a whole job, not on one leg of a matrix, so making that group pull the digest would make all three integration groups wait for `images` and start about two minutes later. Since the simulator is test-only and never reaches the VPS, the double build stays, and it is the only one.

Nothing changes on a laptop without bake: `infra/docker-compose.yml` now has `image: ${LAB_IMAGE_<NAME>:-event-sourcing-lab-<service>}` on every built service, with a default equal to the name compose already gave it, and the `Makefile` uses `UP_BUILD ?= --build`. The `make up-*` targets keep building locally.

## Pull by digest

The `.github/actions/lab-stack` action takes the map in its `images` input and the fork flag in its `fork` input, both from `images`. If the map is empty on a run that isn't from a fork, the action fails instead of building, because a broken `images` job must not turn into a silent rebuild that keeps everything green; `docs-image` follows the same rule. With the map, the action checks that every reference is `ghcr.io/...@sha256:` with 64 hex digits, exports `LAB_IMAGE_<NAME>` and `UP_BUILD=--no-build` for the rest of the job, runs `docker compose pull` for the 12 services while the infrastructure boots, and checks service by service that the image compose resolves is the pinned reference and exists locally. After that, `make up-checkout up-transfers up-ledger` starts everything with `--no-build`, and even `make web-e2e-refresh`, which recreates Identity and the BFF at the end, uses the same images.

Each stack job logs lines like `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, which you can compare with the `images.json` of the same run to see that the tested digest is the built digest.

`docs-image` does the same for `study` and `docs`. It used to build the portal with the `/docs/` base, which runs nowhere, because on the VPS `/docs/` is the public site. Now the navigation and accessibility tests read `DOCS_PATH` (default `/docs`, as before, for local runs), and CI runs them against the `study` image served at `/estudo`, the same image the deploy uses.

## Promote

`promote` runs only on a push to `main` and depends on every other job. Its `if:` uses no status function, so the implicit `success()` applies, which means a failed, cancelled or skipped job anywhere blocks it. For each image it runs `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, which only adds the tag to the same manifest, and it checks with `imagetools inspect` that `main` points at the tested digest. Then it writes `release.json`:

```json
{
  "commit": "<commit sha>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

`release.json` is kept as the run's `release` artifact and in the run summary. The artifact lasts 90 days, which is the most GitHub allows for this public repository (the `actions/permissions/artifact-and-log-retention` API answers `maximum_allowed_days: 90`), and then it is gone. It isn't a GitHub release on purpose: a release creates a git tag for every commit on `main` and needs `contents: write`, while the artifact needs read access only.

Every image keeps its `sha-<commit>` tag in GHCR after the artifact expires, but that tag is not a durable record of what was tested, because it can move: a "Re-run all jobs" of that run rebuilds the images and pushes the tag again, and any job with `packages: write` can overwrite it. That's why the deploy doesn't trust it by default, as the deploy section explains.

Permissions stay minimal. The whole workflow has `contents: read` and `packages: read`, and only `images` and `promote` get `packages: write`, because they are the two jobs that write to the registry.

## Version tags

`images.yml` doesn't build anything anymore. On a `v*` tag it finds the successful CI run on `main` for the tagged commit, downloads that run's `release.json` and adds the version tag and `latest` to the same digests, checking each one. If the commit never passed CI on `main`, or its `release.json` has expired, the workflow stops and says so, so a version never points at an untested image. It stays separate from `ci.yml` because it reacts to a different event and needs `actions: read` to read the artifact.

## Pull requests from forks

A pull request from a fork gets a token that can't write packages, so `images` would have nowhere to push. The job's first step compares `github.event.pull_request.head.repo.full_name` with `github.repository` and, when they differ, ends without building, with an empty map and its `fork` output set to `true`. Only with that flag does `lab-stack` accept the empty map and fall back to the old behavior with the parallel build on the runner, and `docs-image` builds `study` and `docs` from the same `docker-bake.hcl`. The intent is that a fork's run is slower without failing on permissions, but this path hasn't run yet, because no fork has opened a pull request.

## Onboarding in one command

If you've just cloned the repository, `make lab` gets you a running lab with three demo banks and the console open at http://localhost:5173. It chains five steps, and each one also works on its own:

1. `make bootstrap` (`scripts/onboarding.py bootstrap`) creates `.env` from `.env.example` and fills the secrets the compose file requires with `${NAME:?}`: `PRIVACY_MASTER_KEY`, `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY` and `PASSWORD_PEPPER`. A secret that already has a value is never replaced, and a line that's missing from an older `.env` is appended at the end. When nothing is missing the file isn't even rewritten, so running it twice leaves `.env` byte for byte the same. No value is ever printed, and the file is created with mode 600.
2. `make doctor` checks curl, openssl, npm, Node 20 or newer, the `docker compose` v2 plugin and the Docker daemon, warns when Docker has less than 6 GiB, and holds each secret to the rule its service applies: the master key must decode to exactly 32 bytes, the pepper to at least 32, and the signing key and the BFF session key must be at least 32 bytes of text. When something fails, it tells you what and how to fix it.
3. `scripts/lab.sh` starts the infrastructure and every service the console calls (the same `up-checkout`, `up-transfers` and `up-ledger` targets CI uses), waits for each `/health` and for Mailpit, installs the console and the typed client when `node_modules` is missing, and starts Vite in the background, with its pid in `.lab/web.pid` and its log in `.lab/web.log`.
4. Then it runs `scripts/seed-demo.sh`, which goes through the three demo customers (`ana@uk.demo.test`, `bruno@us.demo.test` and `carla@br.demo.test`, listed once in `scripts/lib/demo-customers.sh`) one at a time. A customer that already has an account in its currency is left as it is, and the script says `already seeded, nothing written`. Otherwise it signs the customer up, or signs them up again when a previous run left the e-mail unconfirmed, which makes Identity revoke the old link and mail a new one; it confirms with the link Identity accepts, opens the account and posts five entries. Every one of those writes carries an `Idempotency-Key` derived from the customer's e-mail and the step, so a rerun that comes before the account list shows the new account replays the same keys instead of opening a second account or posting twice. A run that dies halfway, say on bruno, is finished by the next one without touching ana. A wrong `DEMO_PASSWORD` stops the seed before any money moves, with a message that names the variable.
5. Finally, it signs each of the three customers in through the console itself, which means through the Vite proxy to the BFF and Identity, with the origin and the CSRF header a browser sends. The command only ends when all three get a 200; any other status, including `000` when the console doesn't answer, is printed with the customer's e-mail and fails the command. Identity allows ten sign-ins a minute from one address, and a quick second run goes past that, so a 429 makes both the seed and this check wait ten seconds and try again, up to eight times, instead of failing or signing the customer up again. It then writes the time to `.lab/ready-seconds`, opens the browser (outside CI) and prints the credentials. `make lab-stop` stops the console, after checking that the pid in `.lab/web.pid` still belongs to Vite, and `make down` stops the containers.

The tests in `tests/Scripts/test_onboarding.py` run in `checks` and cover `bootstrap` and `doctor`: a fresh clone gets every secret in a valid shape, a second run doesn't change a byte, a developer's own value survives, a missing line is appended exactly once, the output never carries a secret, and each length rule refuses the wrong value. `.env` is read the way compose reads it, so a quoted value, an `export ` prefix and a repeated name, where the last line wins, are all understood, and the file is created with mode 600 from the start instead of being tightened after the secrets are written. `tests/Scripts/test_seed_demo.py` runs `seed-demo.sh` for real against a fake Identity, Accounts and Mailpit served over HTTP, and proves that a second run writes nothing, that it still writes nothing after the idempotency keys expire, that a rerun inside the projection lag replays the same keys, that a run that died on bruno is finished by the next one without touching ana, that a customer left unconfirmed is confirmed with the new link, that a rate-limited sign-in is tried again, and that a wrong password moves no money. The same file proves that the console gate refuses ana alone, that it reports a console that doesn't answer as `000` instead of ending silently, and that `make lab-stop` leaves alone a process that reused the pid. A drift test reads `infra/docker-compose.yml` and fails when a `${NAME:?}` shows up that `bootstrap` doesn't know, so the README can't fall behind a new key again. Each of these tests was seen failing against deliberately broken code.

The `onboarding` job proves the whole command on every push. It starts from a fresh checkout, checks that there's no `.env`, no `node_modules` and no running container, runs `make lab` and writes the time to the run summary. Then it runs `make bootstrap` and `make lab` again and checks that the hash of `.env` didn't change, that the output says `already seeded, nothing written` for each of the three customers, that all three sign in through the console, and that the running console was reused. The first run must report three customers seeded and three sign-ins.

In run 49800806236, the first one where the job passed, `make lab` was ready 63 s after the fresh checkout: `.env` and `doctor` took under a second, the infrastructure and the twelve services answered `/health` at 52 s (with the images pulled in that window), the console was installed and up at 59 s, and the seed and the sign-in finished at 63 s. The second run finished in 4 s, generating no secret, seeding nothing and reusing the console. The whole job took 80 s from start to end.

CI doesn't prove everything, and here's what it leaves out:

- In CI the service images are pulled by the digest the `images` job published (`lab-stack` with `stack: images` only pins the digests and starts nothing). On a laptop the first run builds those images, so the CI time isn't what a first-time clone takes.
- A GitHub runner has more memory and a faster network than a typical 8 GB machine, and the time is measured once per run, with no repetition.
- No browser opens in CI. Signing in through the console's proxy proves the chain from Vite to the BFF, Identity and the seed, but not the screen; the `e2e` jobs cover the screen.
- The partial failures (a run that dies on bruno, an unconfirmed e-mail, a rerun inside the projection lag, expired idempotency keys) are proven against the fake services in `tests/Scripts`, not against the real stack: the `onboarding` job only sees a clean first run and a second run.
- The command assumes the default ports are free. If something else holds 5173, or `.env` changes the ports, `make lab` waits on the defaults and fails naming the service that didn't answer.

## The pipeline guard

`scripts/ci-test-coverage.py` runs in `checks` and fails the run in two cases. The first one was already there: a test project that needs infrastructure and isn't run by any integration step. The second came with this change: a job that starts the full stack, or only pins the images with `stack: images`, without waiting for `images` or without passing the digests and the fork flag to `lab-stack` (it would quietly go back to compiling), a `promote` that doesn't wait for every other job, and a `promote` whose `if:` isn't exactly `github.event_name == 'push' && github.ref == 'refs/heads/main'`. That last rule exists because an `always()`, `failure()` or `!cancelled()` in the `if:` would let `promote` run after a red job and tag an image that didn't pass as `main`. In a throwaway copy of the repository, changing the `if:` to `always() && ...` made the guard report it, and the real file passes with zero problems.

## The contract breaking change gate

`api-contracts.yml` is a separate workflow with a single job that runs on every pull request and fails when the change breaks a contract published in `contracts/openapi/`. It compares each contract in the merge commit with the one in its first parent, which is the branch the pull request merges into, and judges every difference by the direction the data travels. In a request, a change breaks when an old request stops being accepted, such as a removed field or a narrowed enum; in a response, it breaks when an old reader stops understanding the answer, such as a removed field or an enum that gained a value. A break only passes with the `api-breaking-change` label and a new entry in `docs/en/API-CHANGELOG.md` that names each broken contract. The check is not required on `main`, because the ruleset asks for a pull request but for no passing check, so a red gate warns the reviewer and does not block the merge by itself. The full rule set, the deprecation policy and what the gate does not cover live in [API-CHANGELOG.md](API-CHANGELOG.md).

It stays out of `ci.yml` because it also listens to `labeled` and `unlabeled`, and adding the label shouldn't rerun the whole stack, which is also why `promote` doesn't wait for it. The same job runs the gate's own tests (`tests/scripts/test_openapi_breaking.py`), which build a throwaway repository with a base commit and a pull request commit and run the real script against it. Run over the history of `contracts/openapi/`, the gate flagged four commits that would have needed an entry and raised no false positive on the rest, and those four are in the changelog.

## Deploying to the VPS

`scripts/deploy-vps.sh` pulls by digest by default. This path is written and checked locally, but it hasn't run against the server yet.

1. It resolves the release. Without `LAB_RELEASE`, it takes the latest successful CI run for a push to `main`, through `gh run list`. With `LAB_RELEASE=<sha>`, it takes that commit's successful run and stops if there isn't one.
2. It downloads that run's `release.json` with `gh run download`. If it can't read the file (it expired, the run predates `promote`, or the download failed), it stops, because it no longer knows which digests were tested. Only with `LAB_ALLOW_TAG_FALLBACK=1` does it read the digests the `sha-<commit>` tags point at right now, and it warns you that a moved tag would go unnoticed.
3. It checks out the release commit into a temporary directory with `git worktree add` (running `git fetch` first if the clone doesn't have the commit yet). The console is built from that checkout and `rsync` sends its files to the server instead of your working tree's, so the compose file, the Caddyfile and the seed come from the same commit as the images, and no uncommitted file can reach the VPS. The directory is removed on exit, whether the deploy worked or not. The deploy scripts themselves run from your checkout.
4. It takes the deploy lock on the server (`$LAB_DIR/.deploy.lock`), the same one `scripts/deploy-docs-vps.sh` uses, and waits up to `LAB_WAIT_MINUTES` (20 by default) if another deploy holds it. The lock records who took it and is released on exit; if a deploy dies without releasing it, the script prints the command that removes it.
5. It writes `LAB_IMAGE_ACCOUNTS`, `LAB_IMAGE_IDENTITY`, `LAB_IMAGE_TRANSFERS`, `LAB_IMAGE_BFF`, `LAB_IMAGE_DOCS` and `LAB_IMAGE_STUDY`, all as `name@sha256:`, to `$LAB_DIR/images.env.new` on the server, never to git, and runs `docker compose pull` with that file. Only after the pull succeeds does the file become `$LAB_DIR/images.env`, so a failed pull leaves the previous `images.env` untouched.
6. It runs `up -d --no-build`. `deploy/vps/docker-compose.yml` reads those variables and falls back to `lab/<name>:local` without them.

The health waits, the seed, the Caddy block and the smoke test stay the same. The `compose` helper in `scripts/vps/lib.sh` loads `images.env` before every command, so `reset-vps.sh`, the seed and the docs deploy's rollback use the same digests.

If the GHCR packages are private, the VPS's anonymous pull fails. The script recognizes the answer (`denied`, `unauthorized` and the like) and stops with the two ways out, without printing any secret: make the packages public in the GitHub package settings, or run `docker login ghcr.io` on the VPS with a token that has only `read:packages`. The script never creates a token.

The emergency path is still there. With `LAB_BUILD_ON_VPS=1`, the deploy uses the current `HEAD` instead of a release, and only when the working tree is clean in the `git status` sense (nothing modified and nothing untracked); then it also deploys from a clean checkout of `HEAD`. With a dirty tree it lists what changed and refuses, unless you pass `LAB_ALLOW_DIRTY=1`, which sends the tree as it is and says so in the output. It then builds on the VPS as before, one image at a time under `nice` and `ionice`, and deletes `images.env` only once the build succeeds, so a failed build can't leave the next start falling back to stale `lab/*:local` images.

`scripts/deploy-docs-vps.sh`, which publishes only the two docs editions by building them on the server, takes the same lock, also waits for any `docker build` or `docker pull` running on the server, and drops `LAB_IMAGE_DOCS` and `LAB_IMAGE_STUDY` from `images.env` so the image it just built is the one that starts. Before that it keeps a copy of `images.env` next to the Caddyfile and the compose file, and its rollback puts that copy back and restarts `edge`, `docs` and `study` through the `compose` helper, so undoing a docs deploy returns to the tested digests.

## Known gaps

- The third-party actions (`docker/setup-buildx-action@v3`, `docker/login-action@v3`, `docker/bake-action@v6`) are pinned by major version tag, not by commit SHA, in jobs that hold `packages: write`. A moved tag in the action's repository would change the code that runs with that token. `images.yml` on `main` already followed the same pattern.
- Every push to a pull request from this repository publishes 18 public `sha-<merge commit>` images to GHCR, and nothing deletes them. A periodic cleanup of the versions that never became `main` or a version tag is still missing.
- `fakeservicebus` is built twice per run, as explained in "Build once".

## Measured timings

Every number in this section comes from `gh run view` and uses a single method. A run's time goes from the run's `createdAt` to its `updatedAt`, and a job's time goes from the job's `startedAt` to its `completedAt`.

| Pipeline | Run | Run time | Note |
|---|---|---|---|
| Serial, one job after another | 49561679006 on `main` | 2,634 s (about 44 min) | the last successful run of the serial pipeline; `integration` alone took 2,294 s. The very last serial run, 49635181853, failed at 1,204 s |
| Parallel, each stack job building its own images | 49672632812 on `main` | 468 s | `contracts-and-front`, at 463 s, was the longest path |
| Build once and promote | 49677801736 on the pull request | 505 s | `images` at 126 s, `contracts-and-front` at 355 s after it |
| Build once and promote | 49679478785 on the pull request | 495 s | `images` at 155 s, `contracts-and-front` at 333 s after it |

The run time got slightly worse, from 468 s to 495 to 505 s, and that's expected: the longest path is now `images` followed by the slowest stack job, and the compile that left the stack jobs came back, once, in `images`. The win is elsewhere. The stack jobs got shorter (in run 49679478785, `contracts-and-front` went from 463 s to 333 s, `docs-live` from 358 s to 259 s, the `e2e` shards from 299 to 388 s down to 245 to 263 s, and `docs-image` from 139 s to 85 s), the sum of every job fell from 3,154 s to 2,965 s in run 49677801736 and 2,884 s in run 49679478785 and, above all, there is now one artifact per commit, tested by the same digest the deploy will pull. With a cold cache, in this pipeline's first run (49676913767, cancelled after the step that followed it failed), the bake step took 228 s, so a commit that changes `src/` pays about 4 min in `images` before the stack jobs start.
