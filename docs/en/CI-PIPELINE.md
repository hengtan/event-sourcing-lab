# CI pipeline: build once, promote by digest

Read this page to see what each job in `.github/workflows/ci.yml` does and why it exists, how long the pipeline takes, and how it is designed so that the image that passed the tests is exactly the image the VPS runs. It also covers the cheap checks that run before any image is published, the single check that sums up each workflow and that the rule on `main` should require, how a server fetches everything a release deploys on its own, what happens on a pull request from a fork, the script that stops CI from silently dropping tests, the rules every workflow follows (actions pinned to a commit, no token left in `.git/config`, a time limit on every job and write access only where it's used), the test results and coverage each job publishes in its summary, the CodeQL analysis, the dependency review on every pull request, the questions CI asks the running system after the traffic, and the emergency path that builds on the VPS itself.

Portuguese original: [../PIPELINE-DE-CI.md](../PIPELINE-DE-CI.md)

## What has run and what is only written

Part of the pipeline only fires on a push to `main`, a `v*` tag, a pull request from a fork or a manual deploy, and not all of those have happened since each part was written. So it helps to keep what has been proven apart from what is still waiting for its first run:

| Part | Status |
|---|---|
| `images`, the stack jobs pulling by digest and `docs-image` against the `study` image | has run on pull requests from this repository, with the digests checked in the logs |
| `guardrails` gating `images` | has run: in run 49733812216, started by hand on a proof branch where a source of a public page changed and the page was never acknowledged, `guardrails` failed in 21 s, `images` and the stack jobs were skipped, and nothing was built or published |
| `ci-ok` and `docs-ok` | have run green and red: green in runs 49733699928 and 49733699927; `ci-ok` red in run 49731809062, where only `checks` failed, and in 49733812216, where the skipped and cancelled jobs counted as failures; `docs-ok` red in run 49733816420 |
| A rule on `main` requiring `ci-ok` and `docs-ok` | doesn't exist: the repository's `main` ruleset blocks branch deletion and force pushes and requires a pull request, but it requires no check, so a red pull request can still be merged |
| `promote` (the `main` tag and `release.json`) | has run on `main`, in runs 49692027374, 49693799292 and 49712617424. It hasn't run yet with `ci-ok` among its dependencies, because that only happens on the first push to `main` after this change |
| The `console` and `release` images, fetched without credentials and checked in `docs-image` | have run on a pull request from this repository, in run 49733239639: `docs-image` fetched both without credentials and its three new steps passed |
| `promote` checking the `release` image, tagging it `promoted-<commit>` and fetching the release from the commit alone | written, not yet run: it only fires on a push to `main`. The same steps were rehearsed against a local registry, outside CI |
| A server fetching the release with `scripts/vps/fetch-release.sh` | has never run on the VPS, and no deploy uses what it fetches yet |
| Version tags through `images.yml` | written, not yet run: it only fires on a `v*` tag |
| The fork pull request path | written, not yet run: no fork has opened a pull request |
| The VPS deploy by digest (`scripts/deploy-vps.sh`) | written, not yet run against the server |
| Actions pinned by SHA, `persist-credentials: false`, `timeout-minutes` on every job and write scopes named per job | has run on the pull request that introduced the rule, with `scripts/workflow-hygiene.py` green in `guardrails`. The Pages `deploy`, the `retag` job in `images.yml` and the nightly `ledger-model` haven't run with the pins yet, because they only fire on `main`, on a `v*` tag or on the schedule |
| Invariants after the traffic (`scripts/ci-invariants.py`) and full logs as an artifact | the invariants ran green in `contracts-and-front` and in all three `e2e` parts of run 49818224620, each job reading the trial balance of `br`, `default`, `uk` and `us`, six outbox tables (`antifraud`, `inventory`, `invoices`, `notifications`, `orders`, `payments`) and six dead-letter topics. In the same run a timing test in `integration` failed for a reason unrelated to this change, and the failure path wrote the `compose-logs-integration-accounts` artifact, 186 KB and kept for seven days |
| Test results and coverage in the summary of `build-and-unit` and of each `integration` leg, with the raw files kept as an artifact | ran in run 49853967165, on a pull request: the `build-and-unit` summary listed the solution's 25 test assemblies plus the replay and the timing parity runs, and each `integration` leg named every skipped test, the three Debezium tests and the six observability tests the guard already notes. The unit test step went from 77 s to 113 s with the coverage collector, timing parity stayed at 11 s, and three integration legs got at most 8% slower (154 to 165 s, 165 to 172 s and 226 to 231 s) and the fourth got 15% faster (269 to 229 s) |
| `dependency-review` | ran red in run 49853967165: the compare API answered 403 because the repository's dependency graph is turned off (the repository SBOM answers 404 too). The job fails closed, as it should, and stays red until the owner turns on the dependency graph in the repository's security settings |
| CodeQL (`codeql.yml`) | ran: in run 49853967321, on a pull request, all four languages finished without alerts, because on a pull request the analysis only reports the lines the change touched; in run 49857009161, started by hand on the branch, the full analysis opened 365 alerts (see "The first CodeQL run"). The weekly schedule only fires after the merge |

When each of these runs for the first time, this table changes along with the number of the run that proves it.

## The job graph

```text
guardrails ─> images ─┬─> contracts-and-front ─┐
                      ├─> e2e (3 shards) ──────┤
                      ├─> docs-live ───────────┤
                      ├─> docs-image ──────────┤
                      └─> vps-boot ────────────┤
checks ────────────────────────────────────────┤
build-and-unit ────────────────────────────────┼─> ci-ok (always runs) ─> promote (push to main only)
integration (4 groups) ────────────────────────┘
```

| Job | Why it exists | Waits for |
|---|---|---|
| `guardrails` | The checks that take seconds and start nothing: the secret scan, the pipeline guard, workflow lint and hygiene, both compose files, the VPS compose hardening policy and the fingerprints of the public docs | nothing |
| `images` | Builds the 16 service images, the public docs site (`docs`), the study edition (`study`) and the console (`console`) in a single `docker buildx bake` run, pushes them to GHCR tagged `sha-<commit>` and publishes the name to digest map. Once the map exists, it builds the `release` image, which carries `release.json` and the commit's deploy files | `guardrails` |
| `checks` | The demo seed, visual docs, alert and SLO rules, Kubernetes and KEDA manifests, Bicep, the docs portal build, the check of the 12-minute tour (`docs-public/tests/walkthrough.test.mjs`), the tests of the script that fetches a release and the tests of the guardrails themselves | nothing |
| `build-and-unit` | Builds the solution with warnings as errors, replays the corpus against the approved files, runs the unit tests and then the timing parity tests alone on the runner. It then writes the result of each test assembly and the line coverage to the job summary, and keeps the TRX and Cobertura files as an artifact | nothing |
| `dependency-review` | On a pull request, compares the manifests with the base and fails on a new or updated dependency with a known high or critical vulnerability. Outside a pull request there's no base to compare against, so it says so in the summary and passes, which means `ci-ok` never sees it skipped | nothing |
| `integration` | Four groups of integration tests against real infrastructure (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO and, in one group, Keycloak), with no service image, except the Service Bus simulator (see the exception below). The fourth group runs only the broker chaos tests, which kill the Kafka container, so they never share a broker with another suite, and `scripts/ci-trx-ran.py` fails the step if none of them ran or any of them skipped ([MENSAGERIA.md](../MENSAGERIA.md)). Each leg publishes the results and coverage of the suites it ran in its summary, naming every skipped test | nothing |
| `contracts-and-front` | OpenAPI contracts up to date, the typed client, the front, a video of the console part of the five stops of the 12-minute tour, with a customer of another bank opening an account that isn't theirs (the `tour-video` artifact) and the short session e2e against the running services | `images` |
| `e2e` | The browser end to end suite with accessibility checks, dealt out to three stacks | `images` |
| `docs-live` | The docs portal against the services (Schemathesis, examples, snippets, Try it) | `images` |
| `docs-image` | Serves the `study` image the VPS runs at `/estudo` and runs the navigation, language switch, security policy and axe tests on it; it also serves the `docs` image and checks the routes the VPS health check uses; finally it fetches the `release` image and the console without credentials, compares them with the commit and serves the console behind the Caddyfile of the same release | `images` |
| `vps-boot` | Boots `deploy/vps/docker-compose.yml` on the runner with the deploy library, checks every container's hardening with `docker inspect` and `docker top`, seeds and runs the public smoke behind a Caddy with a local CA ([DEMO.md](DEMO.md), section Hardened containers) | `images` |
| `ci-ok` | Always runs, even after a failure or a cancellation, and is green only when every job above succeeded. It is the check the rule on `main` should require | all of them except `promote` |
| `promote` | Only on a push to `main`, after every other job passed: checks the `release` image, tags each tested digest as `main`, tags the `release` image `promoted-<commit>` and keeps `release.json` | all of them, `ci-ok` included |

Only `images` waits for `guardrails`, and only the jobs that need the services wait for `images`. The infrastructure-only jobs (`checks`, `build-and-unit` and the integration matrix) start right away, so the wall time is the path through `guardrails`, `images` and the slowest stack job, plus the few seconds `ci-ok` takes.

## Guardrails before anything is published

`images` is the only job that writes to the registry on a pull request, and it used to start in the first second, alongside the secret scan. A commit with a key in the code had its 18 images built and published to GHCR, which is public, while `checks` was still looking for the key. Now `images` waits for `guardrails`, a job that starts no service container and finishes in about 20 s (18 s in run 49733699928, and 21 s when it failed in run 49733812216), and the jobs that publish nothing still wait for no one.

The job runs six steps, and `make guardrails` runs the same six, in the same order, on your machine:

| Step | What it stops |
|---|---|
| `scripts/secret-scan.sh --all` | a secret in any tracked file |
| `python3 scripts/ci-test-coverage.py` | a test project that no job runs, or one of the gates of the job graph being loosened (see "The pipeline guard") |
| `scripts/actionlint.sh` | an invalid workflow or a shell script with a mistake, in the workflows and in the composite actions |
| `python3 scripts/workflow-hygiene.py` | an action pinned by tag, a checkout that keeps the token, a job without `timeout-minutes`, a write scope granted to the whole workflow, or a job-level `write-all` (see "Rules every workflow follows") |
| `scripts/compose-check.sh` | a compose file that doesn't resolve, the lab's (`infra/docker-compose.yml`) or the one the VPS runs (`deploy/vps/docker-compose.yml`) |
| `scripts/docs-check.sh` | a source of a public page that changed without the page being read again |

What `guardrails` guarantees is that nothing is published from a commit that fails one of these six checks. It doesn't wait for the tests: a `sha-<commit>` image is still published before the tests finish, which is why only `promote`, after everything is green, moves the `main` tag.

To fit in front of `images`, the secret scan had to get faster. It used to start one `grep` per pattern for each file, 14 processes for each of the roughly 1,500 tracked files, and took 48 s on the runner (run 49712617424) and 222 s on a laptop. Now a single `grep` with all 14 patterns decides whether the file has any hit, and only a suspect file goes through the patterns one by one to find the line, which takes 7 s on the runner (run 49731809062) and 16 s on the same laptop. The rewrite also closed a defect that let a file with thousands of hits through, described in [AGENTES.md](../AGENTES.md).

`scripts/compose-check.sh` runs `docker compose config --quiet` on both files with every profile on. A required variable (`${NAME:?}`) gets a placeholder value just for the check, because what matters here is the shape of the file, and a variable with no default that nobody declared fails it, because it would start empty. For the lab's file, declaring a variable means listing it in `.env.example`.

The tests of the guardrails themselves live in `tests/Scripts/ci-guards.test.py`. There are 49 of them, and most break one rule at a time in a copy and expect the refusal. They run with `make guards-test` and, in CI, at the end of `checks`, off the path that leads to `images`.

## One check per workflow: `ci-ok` and `docs-ok`

A branch rule requires checks by name, and `ci.yml` has nine jobs ahead of the aggregate, two of them matrices whose names change whenever a group is added or removed. Requiring each name is brittle, and there is a worse trap: GitHub treats a required check that was skipped as passing, so a job that never runs because its dependency failed doesn't block the merge. That's why each workflow ends in an aggregate job, `ci-ok` in `ci.yml` and `docs-ok` in `docs.yml`, and those two names are the ones the rule on `main` should require.

The aggregate depends on every job in the workflow except the one that publishes (`promote` in one, `deploy` in the other) and runs with `if: always()`, so it is never skipped. Its only step hands `toJSON(needs)` to `scripts/ci-ok.py`, which prints each job's result, writes the same table to the run summary and exits with zero only when every result is `success`. A `failure`, `cancelled` or `skipped` result counts as red, and so does an empty or unreadable list, so that a configuration mistake can't turn into a green check. There is no list of jobs that are allowed to be skipped, because no job in this graph is skipped in a healthy run: on a fork pull request `images` succeeds with an empty map instead of being skipped.

`promote` now depends on `ci-ok` as well, and the docs `deploy` on `docs-ok`. Because their `if:` still uses no status function, a red aggregate blocks the publication.

Three runs show the behavior. In 49731809062 only `checks` failed and `ci-ok` ended with `ci-ok: not green: checks`. `promote` was skipped there too, but that doesn't prove the gate, because the run was a pull request, where `promote` is skipped by its event condition even when everything passes. In 49733812216 `guardrails` failed, `images` and the stack jobs were skipped, the rest were cancelled by hand, and `ci-ok` still ran and listed all nine jobs as not green. In 49733699928, with everything green, it passed in 6 s.

The rule on `main` doesn't require these checks yet, and creating it is a decision for the repository owner. The `main` ruleset that exists today blocks branch deletion and force pushes and requires a pull request. What is missing is a required status checks rule with the contexts `ci-ok` and `docs-ok`, coming from GitHub Actions, without requiring the branch to be up to date with `main`, so that parallel pull requests don't queue behind each other. No check from a path-filtered workflow belongs on that list, because a required check that is never reported leaves the pull request waiting forever.

## Workflow lint

`scripts/actionlint.sh` runs actionlint 1.7.12 from the `rhysd/actionlint` image, pinned by digest, which ships with shellcheck 0.11.0. The container runs with no network, with the repository mounted read-only and as the user who called the script, because the image's default user can't enter a checkout with mode 0700 (that is how five of the lint's own tests failed in run 49731809062). actionlint checks the workflow syntax and the `${{ }}` expressions and passes every `run:` block through shellcheck.

It doesn't look at `run:` in composite actions, and that is where `lab-stack` and `lab-env` keep a good share of the pipeline's shell. `scripts/action-scripts.py` extracts each script from those actions into a file whose lines match the lines of `action.yml`, so a shellcheck finding points at the right line, and it refuses three things: a `${{ }}` expression inside the script (the value has to arrive through `env:`, otherwise the text of an input becomes code), a `shell:` other than bash, and a folded block (`>`), whose lines would be joined.

On its first run the lint found six problems, all fixed along with it. In `ci.yml`, an `export VAR="$(...)"` hid the command's exit code (SC2155). In `lab-stack`, two expressions were interpolated straight into the script (SC2296, and the SC2193 that came with it in the comparison of the stack type) and now arrive through `env:`, and the service list and the compose command, which were expanded unquoted (SC2086), became arrays.

## Docs fingerprints in the hook

Every public page declares the sources it depends on, and `docs-public/sources.lock.json` keeps the fingerprint of each one. That comparison already ran in the `public` job of `docs.yml`, after installing the dependencies and before the tests and the build. `scripts/docs-check.sh` runs only the comparison (`node docs-public/build/sources.mjs check`, which uses nothing but Node's built-in modules) in about 1 s on a laptop and 2 s on the runner, so it now runs in two more places: in `guardrails` and, with `--staged`, in the pre-commit hook.

A dependency version bump doesn't fail this check, and not because of an exception in the fingerprint. The lab uses NuGet central package management (`ManagePackageVersionsCentrally` in `Directory.Build.props`), so versions live only in the root `Directory.Packages.props`, which no page cites. The `*.csproj` files in the service folders carry no version: when they change, the change is structural, such as a project reference, a new package or the target framework, and that should flag the page. The `package-lock.json` files sit under `clients/`, `docs-site/` and `docs-public/`, and none of those folders is a page source. `docs-public/tests/sync.test.mjs` pins that condition: it fails if central package management leaves `Directory.Build.props`, if a `.csproj` inside a source gains a `Version=` or `VersionOverride=` on a package, or if a source starts to contain `Directory.Packages.props` or a lock file. If that ever happens, whether to leave those files out comes back on the table with the real case in front of it.

In the hook, what matters is what is about to be committed, not what is in the working tree. `--staged` exports the index to a temporary folder with `git checkout-index` and runs the comparison there, so a commit that carries the source without the acknowledged `sources.lock.json` is refused, and so is one that carries the lock without the source. The script follows the `GIT_INDEX_FILE` that git hands to the hook, including when the path is relative, on a plain commit, or points to a temporary index, on `git commit -a` or a commit with paths. The hook only exists where someone ran `make hooks`, which is why `guardrails` repeats the check.

## Build once

Before this change, every stack job (`contracts-and-front`, the three `e2e` shards and `docs-live`) built the 12 service images on its own. In run 49672632812 on `main`, the `lab-stack` step that builds the images, boots the infrastructure and waits for every service took 115 to 145 s in each of those jobs; in run 49679478785, pulling by digest, the same step took 58 to 73 s. That was five identical builds of the same commit, and the VPS did a sixth.

Now `docker-bake.hcl` at the repository root describes every image. The 16 service targets come from the same `src/Services/Dockerfile`, whose build stage compiles the hosts in `Services.slnf` once, so the bake compiles once and each target copies its own output. `docs` comes from `docs-public/Dockerfile`, and `study` comes from `docs-site/Dockerfile` with the same arguments the VPS uses (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). `console` comes from `clients/web/Dockerfile`: a Node stage runs the same `scripts/vps/build-console.sh` the workstation uses for a deploy, so the console in the image is the public demo build, without the commerce screens and with the links to the documentation and to the demo guide. The final stage is `scratch` with the output in `/dist`, so the image runs nothing and only carries the console's files. Every image carries the OCI labels `org.opencontainers.image.source` and `org.opencontainers.image.revision`.

The cache lives in the GitHub Actions cache (`type=gha`). The compile stage goes into a `services` scope that only one target writes, so the 16 targets don't race on the same index, and each docs site has its own scope. A commit that doesn't touch `src/` reuses the whole compile.

The job ends with `images.json`, which maps each name to `ghcr.io/<owner>/<repo>/<name>@sha256:<digest>`. You get it as the job output, as the `images` artifact and in the run summary, and the job checks that the map has one entry for every bake target.

Only then does the job build the `release` image, in a second bake with a single target, because it needs the digests the first bake just pushed. It is also `scratch`, and under `/release` it carries `release.json` (the commit, the run and every image's digest), the whole `deploy/vps` directory (the compose file and the edge Caddyfile) and the `seed-demo.py`, `smoke-public.py` and `smoke-public.sh` scripts, all from the same commit. Its digest leaves the job in the `release` output, apart from the map, since an image can't list its own digest.

There is one exception, and it is deliberate. The checkout integration group still builds `fakeservicebus` on its own runner, while `images` also builds and pushes it. GitHub Actions only accepts `needs` on a whole job, not on one leg of a matrix, so making that group pull the digest would make all four integration groups wait for `images` and start about two minutes later. Since the simulator is test-only and never reaches the VPS, the double build stays, and it is the only one.

Nothing changes on a laptop without bake: `infra/docker-compose.yml` now has `image: ${LAB_IMAGE_<NAME>:-event-sourcing-lab-<service>}` on every built service, with a default equal to the name compose already gave it, and the `Makefile` uses `UP_BUILD ?= --build`. The `make up-*` targets keep building locally.

## Pull by digest

The `.github/actions/lab-stack` action takes the map in its `images` input and the fork flag in its `fork` input, both from `images`. If the map is empty on a run that isn't from a fork, the action fails instead of building, because a broken `images` job must not turn into a silent rebuild that keeps everything green; `docs-image` follows the same rule. With the map, the action checks that every reference is `ghcr.io/...@sha256:` with 64 hex digits, exports `LAB_IMAGE_<NAME>` and `UP_BUILD=--no-build` for the rest of the job, runs `docker compose pull` for the 12 services while the infrastructure boots, and checks service by service that the image compose resolves is the pinned reference and exists locally. After that, `make up-checkout up-transfers up-ledger` starts everything with `--no-build`, and even `make web-e2e-refresh`, which recreates Identity and the BFF at the end, uses the same images.

Each stack job logs lines like `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, which you can compare with the `images.json` of the same run to see that the tested digest is the built digest.

`docs-image` does the same for `study` and `docs`. It used to build the portal with the `/docs/` base, which runs nowhere, because on the VPS `/docs/` is the public site. Now the navigation and accessibility tests read `DOCS_PATH` (default `/docs`, as before, for local runs), and CI runs them against the `study` image served at `/estudo`, the same image the deploy uses.

`docs-image` is also where the `release` image and the `console` are proven before anything is promoted. It runs `scripts/vps/fetch-release.sh --image <digest>` with an empty Docker configuration, which means no credentials at all, the way a server would, and that only works when both packages are public. It then compares what came back with the checkout (`deploy/vps` and the three scripts byte for byte, and `release.json` against the map from `images`) and uses `docker compose config`, with every profile turned on, to check that the services the lab builds resolve to exactly the digests in the generated `images.env`. Finally it starts a `caddy:2-alpine` with the Caddyfile and the console of that same release, mounted as on the VPS, and checks that `index.html` has no inline script or style, that the security policy it serves is the one the console's tests pin in `clients/web/deploy/Caddyfile`, that assets come with an immutable cache header, that the bundle was built without the commerce screens, and that it carries the demo guide links `build-console.sh` bakes in. Swapping the console's `Dockerfile` for a build without that script made this last check fail.

## Promote

`promote` runs only on a push to `main` and depends on every other job, `ci-ok` included. Its `if:` uses no status function, so the implicit `success()` applies, which means a failed, cancelled or skipped job anywhere blocks it. Before it touches any tag, it fetches the `release` image by the digest `images` published and checks that its `release.json` is for this commit and this run and lists exactly the tested digests; if anything differs, nothing is promoted. Then, for each image, it runs `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, which only adds the tag to the same manifest, and it checks with `imagetools inspect` that `main` points at the tested digest. The `release` image gets the `main` and `promoted-<commit>` tags the same way. Last, it fetches the release again, this time from the commit alone and without credentials, and compares it with the first fetch. The `release.json` that becomes the artifact is the one that came out of the image:

```json
{
  "commit": "<commit sha>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

`run_attempt` is the attempt that built the images: a "Re-run failed jobs" doesn't run `images` again, so the digests and `release.json` stay the ones from the first attempt.

`release.json` is kept as the run's `release` artifact and in the run summary. The artifact lasts 90 days, which is the most GitHub allows for this public repository (the `actions/permissions/artifact-and-log-retention` API answers `maximum_allowed_days: 90`), and then it is gone. It isn't a GitHub release on purpose: a release creates a git tag for every commit on `main` and needs `contents: write`, while the artifact needs read access only.

Every image keeps its `sha-<commit>` tag in GHCR after the artifact expires, but that tag is not a durable record of what was tested, because it can move: a "Re-run all jobs" of that run rebuilds the images and pushes the tag again, and any job with `packages: write` can overwrite it. That's why the deploy doesn't trust it by default, as the deploy section explains.

In the `release` package, each tag says something different. `sha-<commit>` only says the image was built from that commit, and it exists for pull requests and for a `main` that later failed too. `promoted-<commit>` is written by `promote` alone, so it is the tag that says the commit passed every job. `main` points at the latest promoted one.

Permissions stay minimal. The whole workflow has `contents: read` and `packages: read`, and only `images` and `promote` get `packages: write`, because they are the two jobs that write to the registry. The pipeline guard refuses that permission at the workflow level and on any job that doesn't wait for `guardrails`.

## The release a server fetches on its own

The `release` artifact needs an authenticated call to the GitHub API and is gone after 90 days, so a server had no way to find out by itself what to deploy: the workstation read `release.json` with `gh`, built the console and sent everything over `rsync`. The `release` image changes that, because it and the `console` are public packages you read with an anonymous `docker pull`, and they don't expire.

```bash
scripts/vps/fetch-release.sh <commit> <directory>
```

The script takes the full commit and a directory that doesn't exist yet. It pulls `release:promoted-<commit>`, copies `/release` out with `docker create` and `docker cp`, validates `release.json`, writes `images.env`, and only then pulls and unpacks the console that `release.json` pins. You end up with `release.json`, `images.env`, `deploy/vps`, `scripts` and `web`, which is everything a deploy by digest uses besides the service images. It needs only `docker` and `python3`, removes the container and the image it used, and writes to a temporary directory next to the target that gets its final name once everything checked out, so a fetch that fails leaves nothing half written.

What it refuses is the part that matters:

- A commit that isn't 40 hex digits, an extra argument, or a directory that already exists or is a symbolic link, even one that points nowhere, exits with 64 before any call to Docker.
- If the `promoted-<commit>` tag doesn't exist, it exits with 66 and says CI didn't promote that commit. The `sha-<commit>` tag is never read.
- A refused pull exits with 1 and explains that the package doesn't exist or is private, with the path through the GitHub interface to make it public. A registry that can't be reached also exits with 1, and is never mistaken for a commit that wasn't promoted.
- A `release.json` for another commit, with no run or with no images is refused, and so is any image that isn't `ghcr.io/hengtan/event-sourcing-lab/<name>@sha256:` with 64 digits and a name equal to its key. That rule is stricter than the one in `deploy-vps.sh`, which accepts any `ghcr.io` repository.
- A release that lacks an image its own compose file reads through `${LAB_IMAGE_...}`, or that has no `console`, is refused, because without the variable compose would fall back to `lab/<name>:local`.
- A missing expected file, a symbolic link in the release image or in the console, or a console without `index.html` is refused as well.

`images.env` gets one line for every `LAB_IMAGE_` variable the compose file of that release reads, plus `LAB_IMAGE_CONSOLE`. The list comes from the compose file that came in the image, not from a list inside the script, so a release that starts running one more service doesn't depend on the server having the newest script.

With `--image <reference by digest>`, the script unpacks an image that was built but not promoted, and it says that promotion wasn't checked. That is how `docs-image` and `promote` check the candidate of their own run.

The scenarios in `tests/Scripts/fetch-release.test.sh` (`make fetch-release-test`, in the `checks` job) run the real script against a fake `docker` that plays the registry. The image names come from the compose file in the repository, so one more service on the VPS doesn't break the scenarios. Each refusal was also checked the other way round: the script was changed on purpose 29 times, one rule at a time, and the scenarios ran against each change. 28 of them made at least one scenario fail. The one that didn't drops the check that an `--image` reference starts with the repository's prefix, and it changes nothing, because the 64 hex digit pattern applied to what is left already refuses the same references. After each change the script went back to the original byte for byte.

The script has also run against the real registry outside CI: on a machine with no credentials at all, it fetched the candidate of run 49733239639 from GHCR by digest, with all 19 images pinned, and refused the same commit with 66 when asked without `--image`, because a pull request promotes nothing.

None of this is a deploy yet. `scripts/deploy-vps.sh` didn't change: it still reads the artifact with `gh` and builds the console on the workstation, and `fetch-release.sh` has never run on the VPS. On top of that, the `promoted-<commit>` tag is only as strong as write access to the repository, because any run with `packages: write` can rewrite a tag.

## Version tags

`images.yml` doesn't build anything anymore. On a `v*` tag it finds the successful CI run on `main` for the tagged commit, downloads that run's `release.json` and adds the version tag and `latest` to the same digests, checking each one. If the commit never passed CI on `main`, or its `release.json` has expired, the workflow stops and says so, so a version never points at an untested image. It stays separate from `ci.yml` because it reacts to a different event and needs `actions: read` to read the artifact. `console` is in the `release.json` map, so it gets the version tag along with the other images; the `release` image is outside the map and doesn't.

## Pull requests from forks

A pull request from a fork gets a token that can't write packages, so `images` would have nowhere to push. The job's first step compares `github.event.pull_request.head.repo.full_name` with `github.repository` and, when they differ, ends without building, with an empty map and its `fork` output set to `true`. Only with that flag does `lab-stack` accept the empty map and fall back to the old behavior with the parallel build on the runner, and `docs-image` builds `study`, `docs` and `console` from the same `docker-bake.hcl`. Without digests there is nothing for the `release` image to describe, so on that path the checkout stands in for it in the edge checks. The intent is that a fork's run is slower without failing on permissions, but this path hasn't run yet, because no fork has opened a pull request.

## Test results and coverage in the job summary

When a test job goes red, the first question is which test failed and the second is which tests didn't run at all. That answer used to live only in the console log. Now every `dotnet test` in `build-and-unit` and in the `integration` legs writes a TRX file into a folder of its own under `TestResults/`, and almost all of them also turn on the `XPlat Code Coverage` collector from the `coverlet.collector` package, which `tests/Directory.Build.props` references once for every test project. At the end of the job, `scripts/ci-test-summary.py` reads those folders and writes one row per test assembly to the run summary, with total, passed, failed, skipped and time, followed by the failures with the first line of their message, the skipped tests, and line and branch coverage per assembly. The raw files are kept for seven days as an artifact (`test-results-unit` and `test-results-integration-<group>`).

A skipped test isn't a passing test, so the `integration` legs name every test that skipped. `build-and-unit` runs the whole solution on a runner without the stack, where every test that needs infrastructure skips itself on purpose, so it shows only the count and hundreds of expected names can't bury a failure.

Three choices keep the report honest:

- The timing parity step still runs alone and without the collector, because instrumentation slows the code down and those tests compare millisecond medians. The broker chaos tests also run without coverage, with the TRX they already wrote to `/tmp/broker-chaos`, which the summary step copies into `TestResults`.
- A suite's coverage is the union of its reports: a line counts as covered when any report saw it run, and each branch point keeps the highest number of covered branches. A line is identified by the absolute path of its file and its number. The `filename` of each Cobertura class is relative to a `<source>` root the collector picks per report (the repository root, `src/` or a deeper folder, depending on which projects the test assembly loads), so the same file arrives under different names in different reports; joining the name with its root gives the same line the same key in every report. The first version keyed lines by the bare `filename` and counted one file up to three times: read again with the fix, the reports of run 49863086353 give `Lab.Ledger.Domain` 95.5% (514 of 538 lines) instead of 51.5% (554 of 1076), `Lab.SharedKernel` 96.4% instead of 46.6% and `Lab.Auth` 90.4% instead of 51.0%. With one key per line, the copy the collector writes of each report (in a GUID folder and in the TRX run folder) adds nothing, and `test_one_file_under_different_source_roots_is_counted_once` proves the case of different roots. Generated code in an `obj/` folder, such as `RegexGenerator.g.cs`, is left out, because it measures the generator rather than the lab's own code; the raw file in the artifact still has it. The numbers are per job and don't add up the four legs, so read them as a report, not a threshold.
- The script only reports. It exits 0 whenever its arguments make sense, because `dotnet test` decides whether the job is red, and a report that failed the job would hide the real failure behind its own.

The pipeline guard requires every integration `dotnet test` to end with `--logger "trx;LogFileName=<suite>.trx" --results-directory TestResults/<suite>`, no two runs to share a folder, and both `build-and-unit` and `integration` to publish the summary and keep `TestResults` as an artifact. The report and the collector are the only options a run may add to its command, so a filter hidden among them is still refused.

## CodeQL and dependency review

The repository is public, so GitHub's code analysis and dependency review cost nothing, and both run.

`.github/workflows/codeql.yml` analyses the four languages the repository holds: C# (the services), JavaScript and TypeScript (the console, the typed client and both docs portals), Python (the CI and VPS scripts) and Actions (the workflows and composite actions themselves). Every language runs with `build-mode: none`, which reads the code without compiling it, so the analysis needs no stack and no restore, and with the `security-and-quality` suite. `.github/codeql/codeql-config.yml` leaves out the client generated from the contracts (`clients/typescript/src/generated`) and the build output, so every alert points at a file someone wrote. The workflow runs on every pull request, on every push to `main` to refresh the baseline, and every Monday to pick up the queries GitHub adds to the suite even when nobody pushes. Alerts land in the repository's code scanning tab, which reports its own check. That's why CodeQL stays out of `ci-ok`: a rule on `main` asks for it separately once the first alerts are triaged.

The `dependency-review` job in `ci.yml` runs `actions/dependency-review-action` with `fail-on-severity: high`, so a pull request that adds or updates a dependency with a known high or critical vulnerability goes red. The job runs on every event and only the review step depends on the event being a pull request, which lets `ci-ok` keep treating a skipped job as a failure, with no list of exceptions. The pipeline guard checks both: that the job exists, has no `if:` of its own, runs the review under exactly `if: github.event_name == 'pull_request'` and fails at `high` or below; and that `codeql.yml` covers the four languages, has a schedule, uses the `security-and-quality` suite and reads the config file that leaves the generated client out.

### The first CodeQL run

The full analysis in run 49857009161 opened 365 alerts: 301 in C#, 54 in JavaScript and TypeScript, 10 in Python and none in the workflows. Of those, 22 are security alerts, and here's how each one was triaged:

| Rule | Where | Verdict |
|---|---|---|
| `js/redos` | `tools/docs-visual/lib/i18n.mjs` | real: the pattern nested quantifiers and took 455 ms on a 29-character input. It was replaced by an equivalent pattern without nesting, checked to agree on 300,000 random strings |
| `cs/cleartext-storage-of-sensitive-information` (5) | `HotAccounts.cs`, `EmailDelivery.cs`, `IdentityService.cs` | false positive: the log carries the account id and the e-mail kind, never the address, a token or a balance |
| `cs/log-forging` | `LabWebExtensions.cs` | false positive: the correlation id only reaches the log after `CorrelationContext.Accept`, which takes up to 64 characters from a closed set and replaces anything else with a new id |
| `js/xss-through-dom` (2) | `docs-public/src/app.js`, `root.js` | false positive: search text goes through `esc`, the link comes from the index the build itself writes, and the root redirect only appends `search` and `hash` to a fixed path |
| `js/polynomial-redos` (2) | `clients/typescript/src/index.ts`, `stream.ts` | low risk, not fixed here: the `/\/+$/` runs on the origin the integrator configures, not on user input |
| `js/incomplete-multi-character-sanitization`, `js/bad-tag-filter`, `js/double-escaping` | Markdown copy, docs post-build and diagram lint | false positive: all three work on HTML the build itself produced and never serve the result as HTML |
| `js/file-system-race` (3), `js/file-access-to-http`, `js/regex/missing-regexp-anchor` (2), `py/overly-permissive-file` (2) | build scripts and tests | false positive: they run on the builder's machine or the runner, over the repository's own files; the `0o755` belongs to a stub that has to be executable |

Two of the quality alerts pointed at a real defect and were fixed: `searchOperations` appeared twice in each language of `docs-public/build/lib/ui.mjs`, so the first definition, which the second overwrote, is gone. The rest stay open in code scanning, and none was dismissed: 131 `cs/local-not-disposed`, almost all in tests, 41 `cs/empty-catch-block`, 32 `cs/path-combine`, 28 `js/unused-local-variable`, 20 `cs/catch-of-all-exceptions` and a tail of style rules. The `cs/loss-of-precision` in `HotAccountTests.cs` is the integer division that puts two credits on the same reference, on purpose.

## The pipeline guard

`scripts/ci-test-coverage.py` runs in `guardrails` and fails the run when one of these gates stops holding:

- a test project that needs infrastructure isn't run by any integration step;
- a job that starts the full stack doesn't wait for `images` or doesn't pass the digests and the fork flag to `lab-stack`, so it would quietly go back to compiling;
- the `guardrails` job disappears or stops running the secret scan;
- `packages: write` shows up at the workflow level, or on a job that doesn't wait for `guardrails`, directly or through another job;
- `ci-ok` (or `docs-ok`) doesn't wait for some job other than the one that publishes, waits for the publishing job itself, has an `if:` other than `always()`, doesn't receive `toJSON(needs)` or runs anything besides `scripts/ci-ok.py`;
- any other job uses `always()`, `failure()`, `cancelled()` or `success()` in its own `if:`;
- `promote` (or the docs `deploy`) doesn't wait for every other job, the aggregate included, the `if:` of `promote` isn't exactly `github.event_name == 'push' && github.ref == 'refs/heads/main'`, or `promote` stops tagging the `release` image `promoted-<commit>` or fetching it back from the commit;
- a job or a step uses `continue-on-error`;
- the `concurrency` group of `ci.yml` doesn't include `${{ github.event_name }}`;
- a key under `jobs:` isn't one the guard can read as a job, or a job's `if:` or `needs:` takes more than one plain line;
- an integration `dotnet test` doesn't write its TRX to `TestResults/<suite>`, two runs share a folder, or `build-and-unit` or `integration` stop publishing the test summary and keeping `TestResults` as an artifact;
- the `dependency-review` job disappears, gets an `if:` of its own, stops reviewing under exactly `if: github.event_name == 'pull_request'` or only fails above `high`, or `codeql.yml` stops analysing one of the four languages, loses its schedule, swaps the `security-and-quality` suite or stops reading the config file that leaves the generated client out.

The rule about status functions exists because an `always()`, `failure()` or `!cancelled()` in the `if:` would let `promote` run after a red job and tag an image that didn't pass as `main`. `ci-ok` is the only exception, and it publishes nothing. `continue-on-error`, in turn, would let a red job reach `ci-ok` as `success`.

Each gate has a test in `tests/Scripts/ci-guards.test.py` that breaks it in a copy of the workflow and expects the right message, and another test loosens the real `ci.yml` and `docs.yml`, one gate at a time, and expects the refusal. The guard reads the YAML with regular expressions, so it refuses whatever it can't read instead of guessing. A job id with a capital letter, an underscore or a comment after the colon (`web_bundle:`, `Licenses:`, `extra: # note`) wouldn't open a job of its own for the guard: its lines would be read as part of the job above, and no rule would see that `ci-ok` and `promote` don't wait for it. In the same way, an `if: >-` or an `if:` that carries on to the next line would hide an `always()` from the line the rule reads, and a `needs:` over several lines would hide the dependency. That's why every job key has to be lower case letters, digits and hyphens only, and each job keeps its `if:` and its `needs:` on a single line, which is how both workflows are already written. Package write is matched with any spacing or quoting, and `write-all` counts as package write, because it grants every scope.

## Rules every workflow follows

`scripts/workflow-hygiene.py` reads every workflow in `.github/workflows` and the `action.yml` of every folder in `.github/actions`, ending in either `.yml` or `.yaml`, which GitHub runs alike, and refuses four things, because each of them hands more than the job needs to code nobody reviewed:

- An action from another repository pinned by tag. The `v4` tag can be moved to different code after review, and that code would run with the job's token, including the `packages: write` that `images` and `promote` hold. So every action is pinned to the full commit SHA, with the release in a comment next to it (`actions/checkout@<40 hex> # v4.4.0`), and the guard refuses a short SHA or a pin without the comment. The SHAs are the ones the major versions `main` already used pointed at, not an upgrade: moving to a newer release is a separate change. A local action (`./.github/actions/...`) is part of the commit and needs no pin, and a container action needs the image digest.
- An `actions/checkout` without `persist-credentials: false`. Without it the job token stays in `.git/config`, where every later step can read it, `npm ci` install scripts and test code included. No job in the lab pushes with git, so none of them needs it.
- A job without `timeout-minutes`. GitHub's default is six hours, and a hung container would hold a runner for all of it. Each value is about three times the worst duration measured on recent green runs, so a slow image pull doesn't turn red: `guardrails` 10 (worst 22 s), `images` 20 (347 s), `checks` 15 (208 s), `build-and-unit` 15 (228 s), `integration` 25 (416 s), `contracts-and-front` 20 (376 s), `e2e` 25 (407 s), `docs-live` 20 (341 s), `docs-image` 10 (145 s), `promote` 10 (98 s), and in `docs.yml` `study` 10 (104 s), `public` 20 (313 s) and `deploy` 5 (11 s), plus `api-contracts` 5 (8 s) and the `retag` job in `images.yml` 10, which has never run and gets the same value as `promote`, since it does the same work. The clock starts when the job gets a runner, so time spent in the queue doesn't count.
- A write scope in the workflow's `permissions:` block. It would reach every job, so the guard only accepts `read` or `none` there. `docs.yml` used to grant `pages: write` and `id-token: write` to the whole workflow, which meant the pull request jobs running `npm ci` and Playwright held them too; now only the Pages `deploy` job asks for them. `images.yml` now asks for `packages: write` and `actions: read` in its `retag` job. `ci.yml` already followed the rule, and `ci-test-coverage.py` still refuses `packages: write` on any job that doesn't wait for `guardrails`. A job-level `permissions: write-all` is refused too, because it would hand the job every write scope, including the ones it never uses: a job names each scope it writes. The guard doesn't judge whether a given job deserves the scope it names. A test job that asked for `packages: write` by name would pass this rule and only be caught by the pipeline guard if it didn't wait for `guardrails`, or otherwise in review.

Like `ci-test-coverage.py`, the guard reads the YAML line by line, so it needs no library and no network, and each rule has a test in `tests/Scripts/ci-guards.test.py` that breaks it in a copy of the real workflow and expects the right message. The pins don't move on their own: until the lab has automated dependency updates, a security fix in an action only lands when someone swaps the SHA by hand.

## After the traffic, ask the system

The browser tests and the typed client smoke check what each request answered, but nothing asks the system, at the end, whether it's still sound. So the last step of `contracts-and-front` and of every `e2e` part runs `scripts/ci-invariants.py`, after all of the job's traffic:

| Question | How it asks |
|---|---|
| Does the book balance? | reads `GET /ledger/trial-balance` with an operator token for every tenant in the demo catalog (`default`, `uk`, `us`, `br`) and requires `balanced` to be true and `sumMinor` to be zero. A test checks the journals it posted; this step sees the journals every test posted |
| Is any outbox row stuck? | looks for an `outbox` table in every Postgres database and waits up to 90 s for no row to be left without `published_at`. The traffic has stopped, so a row that's still there is an event that was committed and never delivered. Finding no `outbox` table at all fails too, because the stack always has several, so finding none means the lookup stopped seeing them |
| Did any message die? | lists the Kafka topics ending in `.dlq` and sums the end offset of each partition. Any message there is a handler that ran out of retries, even if the request that caused it got a 202. Finding no `.dlq` topic at all fails too, for the same reason |

The token is signed with the `AUTH_SIGNING_KEY` from `.env`, as `scripts/demo-product.sh` does, lasts five minutes and is never printed. A trial balance that doesn't answer fails too, so a 403 or a service that's down can't pass as green. None of the suites in these jobs poisons a message on purpose, and each job starts a fresh stack, so a dead letter there is a defect. The suites that inject faults on purpose run in `integration`, which doesn't go through this step.

When a stack job fails, the `.github/actions/lab-logs` action writes `docker compose ps` and the full log of every container, with timestamps, one gzip file per service, and uploads them as an artifact kept for seven days, named after the job and the part (`compose-logs-e2e-2`, `compose-logs-integration-checkout` and so on). The `vps-boot` job uses the same action and passes the VPS stack's file, env file and project in `compose-args`. The job used to print the last 80 lines of each service into its log, which often cut off the start of the failure. The job log now shows only the container states, and the rest lives in the artifact.

## Pull request template

`.github/pull_request_template.md` opens every pull request with two sections, what changed and why and how it was verified, and a checklist that restates the gates in `AGENTS.md`: a build with `-warnaserror`, `make test` with every skipped test named, a test that fails when the production code is broken on purpose, `make guardrails` and the secret scan, regenerated contracts and client, both docs editions with `make docs-public-ack`, the money rules, and text with no long dash and no co-author line. When a rule in `AGENTS.md` changes, the template changes with it.

## The contract breaking change gate

`api-contracts.yml` is a separate workflow with a single job that runs on every pull request and fails when the change breaks a contract published in `contracts/openapi/`. It compares each contract in the merge commit with the one in its first parent, which is the branch the pull request merges into, and judges every difference by the direction the data travels. In a request, a change breaks when an old request stops being accepted, such as a removed field or a narrowed enum; in a response, it breaks when an old reader stops understanding the answer, such as a removed field or an enum that gained a value. A break only passes with the `api-breaking-change` label and a new entry in `docs/en/API-CHANGELOG.md` that names each broken contract. The check is not required on `main`, because the ruleset asks for a pull request but for no passing check, so a red gate warns the reviewer and does not block the merge by itself. The full rule set, the deprecation policy and what the gate does not cover live in [API-CHANGELOG.md](API-CHANGELOG.md).

It stays out of `ci.yml` because it also listens to `labeled` and `unlabeled`, and adding the label shouldn't rerun the whole stack, which is also why `promote` doesn't wait for it. The same job runs the gate's own tests (`tests/scripts/test_openapi_breaking.py`), which build a throwaway repository with a base commit and a pull request commit and run the real script against it. Run over the history of `contracts/openapi/`, the gate flagged four commits that would have needed an entry and raised no false positive on the rest, and those four are in the changelog.

## Deploying to the VPS

`scripts/deploy-vps.sh` pulls by digest by default. This path is written and checked locally, but it hasn't run against the server yet. It is still a workstation script and uses neither the `release` image nor the `console` image: the `fetch-release.sh` from the previous section is the base for a deploy that runs on the server itself, and that deploy hasn't been written yet.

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

- The actions are pinned by SHA, but nothing updates those SHAs. Without automated dependency updates, a fix in an action only lands when someone swaps the pin by hand.
- The invariants after the traffic cover the book of the four tenants in the demo catalog, the Postgres outboxes and the Kafka dead-letter topics. They don't look at the simulated Service Bus, which only starts in `integration`, and they don't run in `docs-live`, which this first version leaves out. The tenants are a fixed list that mirrors the demo catalog, so a tenant added to the catalog without being added to the script goes unchecked, and a tenant whose book is empty passes, because an empty book balances. The outbox is found with `to_regclass('outbox')`, that is, on the database's search path: an outbox moved to a schema of its own would be skipped without a word, and the step only fails on that if no database has an outbox left on its search path.
- Every push to a pull request from this repository publishes 19 public images and the `release` image tagged `sha-<merge commit>` to GHCR, and nothing deletes them. A periodic cleanup of the versions that never became `main` or a version tag is still missing. The `promoted-<commit>` tags pile up too, one per promoted commit.
- The public console is built without the commerce screens, and the browser jobs test the default build. For the `console` image, CI checks files, headers and that those screens are absent from the bundle, not how it behaves in a browser.
- `images.yml` doesn't add the version tag to the `release` image.
- `fakeservicebus` is built twice per run, as explained in "Build once".
- The rule on `main` requires neither `ci-ok` nor `docs-ok`. Until the repository owner adds both to the ruleset, the aggregates report, but they don't stop a red pull request from being merged.
- CodeQL and dependency review aren't required checks yet, just like `ci-ok`, so a new alert or a vulnerable dependency turns the check red without blocking the merge. CodeQL's weekly schedule only fires once this workflow is on `main`.
- In `build-and-unit` the whole solution writes its TRX files under VSTest's default name, which carries the time down to the second. Two projects that finish in the same second still get different names, because the logger looks for a free name before writing, but the lookup and the write aren't atomic, and a collision would drop a row from the summary, never from the job's result.
- The guard requires the TRX only on the integration steps, which it already reads. In `build-and-unit` the report is checked through the summary and the artifact, not command by command.
- `guardrails` pulls the actionlint image from Docker Hub on every run. It is pinned by digest, so its content can't change, but if Docker Hub refuses the pull the job fails and nothing is built. It fails closed, and it is still an external dependency on the path of every run.
- shellcheck covers the shell in the workflows and in the composite actions. The files in `scripts/*.sh` don't go through it yet.
- A required check is matched by its context name. Any workflow in the repository with a job called `ci-ok` or `docs-ok` would satisfy the rule, so a new workflow must not reuse those names; today only review stops that.
- GitHub keeps a single pending run per `concurrency` group. On `main`, when pushes arrive faster than runs finish, the waiting run of an intermediate commit is replaced by the run of the newest one, and that intermediate commit is never promoted on its own (the newest one, which contains it, is). The event is part of the group, so a manual run never takes the place of a push run.
- The `workflow_dispatch` path of `ci.yml` has only run in the proof run 49733812216, which ended red on purpose. A green manual run hasn't happened yet.

## Measured timings

Every number in this section comes from `gh run view` and uses a single method. A run's time goes from the run's `createdAt` to its `updatedAt`, and a job's time goes from the job's `startedAt` to its `completedAt`.

| Pipeline | Run | Run time | Note |
|---|---|---|---|
| Serial, one job after another | 49561679006 on `main` | 2,634 s (about 44 min) | the last successful run of the serial pipeline; `integration` alone took 2,294 s. The very last serial run, 49635181853, failed at 1,204 s |
| Parallel, each stack job building its own images | 49672632812 on `main` | 468 s | `contracts-and-front`, at 463 s, was the longest path |
| Build once and promote | 49677801736 on the pull request | 505 s | `images` at 126 s, `contracts-and-front` at 355 s after it |
| Build once and promote | 49679478785 on the pull request | 495 s | `images` at 155 s, `contracts-and-front` at 333 s after it |
| Build once and promote, the last run on `main` before the guardrails | 49712617424 on `main` | 819 s | `images` at 363 s, on a commit that changed `src/`, `docs-live` at 383 s after it and `promote` at 63 s |
| With the console in the bake and the `release` image | 49733239639 on the pull request | 641 s | `images` at 250 s, `contracts-and-front` at 360 s after it |
| Guardrails ahead of `images` and the aggregate check | 49733699928 on the pull request | 560 s | `guardrails` at 18 s, `images` at 125 s starting at second 24, `contracts-and-front` at 398 s after it and `ci-ok` at 6 s |
| The same graph, with `checks` red | 49731809062 on the pull request | 755 s | `guardrails` at 24 s after waiting 42 s for a runner, `images` at 178 s starting at second 107 and a red `ci-ok` at 6 s |

The run time got slightly worse, from 468 s to 495 to 505 s, and that's expected: the longest path is now `images` followed by the slowest stack job, and the compile that left the stack jobs came back, once, in `images`. The win is elsewhere. The stack jobs got shorter (in run 49679478785, `contracts-and-front` went from 463 s to 333 s, `docs-live` from 358 s to 259 s, the `e2e` shards from 299 to 388 s down to 245 to 263 s, and `docs-image` from 139 s to 85 s), the sum of every job fell from 3,154 s to 2,965 s in run 49677801736 and 2,884 s in run 49679478785 and, above all, there is now one artifact per commit, tested by the same digest the deploy will pull. With a cold cache, in this pipeline's first run (49676913767, cancelled after the step that followed it failed), the bake step took 228 s, so a commit that changes `src/` pays about 4 min in `images` before the stack jobs start.

`guardrails` adds its roughly 20 s to the longest path, plus the wait for one more runner, because `images` no longer starts in the first second. With free runners that cost 21 s: in run 49733699928 `images` started at second 24, against second 3 in run 49712617424. With a full queue it costs more: in run 49731809062 `guardrails` waited 42 s for a runner and `images` waited another 41 s after it. `ci-ok` runs in 6 s and needs a runner too, and in the docs run 49733699927 `docs-ok` sat in the queue for 128 s before running its 6 s. The 560 s of run 49733699928 don't compare directly with the 819 s of 49712617424, because there the bake reused the compile (the commit didn't change `src/`) and there was no `promote`.

Run 49733239639 was the first with the console in the bake and with the `release` image. The bake step took 199 s, the `release` image took 5 s, the three new `docs-image` steps added up to 6 s and the `fetch-release.sh` scenarios took 6 s in `checks`. One run can't separate the cost of the console from runner variance, so those 641 s don't say yet how much slower the pipeline got.
