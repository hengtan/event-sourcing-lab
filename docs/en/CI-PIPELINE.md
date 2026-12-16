# CI pipeline: build once, promote by digest

Read this page to see what each job in `.github/workflows/ci.yml` does and why it exists, how long the pipeline takes, and how it is designed so that the image that passed the tests is exactly the image the VPS runs. It also covers the cheap checks that run before any image is published, the single check that sums up each workflow and that the rule on `main` should require, how a server fetches everything a release deploys on its own, what happens on a pull request from a fork, the script that stops CI from silently dropping tests, and the emergency path that builds on the VPS itself.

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

When each of these runs for the first time, this table changes along with the number of the run that proves it.

## The job graph

```text
guardrails ─> images ─┬─> contracts-and-front ─┐
                      ├─> e2e (3 shards) ──────┤
                      ├─> onboarding ──────────┤
                      ├─> docs-live ───────────┤
                      └─> docs-image ──────────┤
checks ────────────────────────────────────────┤
build-and-unit ────────────────────────────────┼─> ci-ok (always runs) ─> promote (push to main only)
integration (4 groups) ────────────────────────┘
```

| Job | Why it exists | Waits for |
|---|---|---|
| `guardrails` | The checks that take seconds and start nothing: the secret scan, the pipeline guard, the workflow lint, both compose files and the fingerprints of the public docs | nothing |
| `images` | Builds the 16 service images, the public docs site (`docs`), the study edition (`study`) and the console (`console`) in a single `docker buildx bake` run, pushes them to GHCR tagged `sha-<commit>` and publishes the name to digest map. Once the map exists, it builds the `release` image, which carries `release.json` and the commit's deploy files | `guardrails` |
| `checks` | The demo seed, visual docs, alert and SLO rules, Kubernetes and KEDA manifests, Bicep, the docs portal build, the tests of the script that fetches a release and the tests of the guardrails themselves | nothing |
| `build-and-unit` | Builds the solution with warnings as errors, replays the corpus against the approved files, runs the unit tests and then the timing parity tests alone on the runner | nothing |
| `integration` | Four groups of integration tests against real infrastructure (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO and, in one group, Keycloak), with no service image, except the Service Bus simulator (see the exception below). The fourth group runs only the broker chaos tests, which kill the Kafka container, so they never share a broker with another suite, and `scripts/ci-trx-ran.py` fails the step if none of them ran or any of them skipped ([MENSAGERIA.md](../MENSAGERIA.md)) | nothing |
| `contracts-and-front` | OpenAPI contracts up to date, the typed client, the front and the short session e2e against the running services | `images` |
| `e2e` | The browser end to end suite with accessibility checks, dealt out to three stacks | `images` |
| `onboarding` | Runs `make lab` on a fresh checkout, with no `.env`, no `node_modules` and no container, until each of the three seeded customers signs in through the console; records the time in the run summary and runs it again to show nothing changes (see "Onboarding in one command") | `images` |
| `docs-live` | The docs portal against the services (Schemathesis, examples, snippets, Try it) | `images` |
| `docs-image` | Serves the `study` image the VPS runs at `/estudo` and runs the navigation, language switch, security policy and axe tests on it; it also serves the `docs` image and checks the routes the VPS health check uses; finally it fetches the `release` image and the console without credentials, compares them with the commit and serves the console behind the Caddyfile of the same release | `images` |
| `ci-ok` | Always runs, even after a failure or a cancellation, and is green only when every job above succeeded. It is the check the rule on `main` should require | all of them except `promote` |
| `promote` | Only on a push to `main`, after every other job passed: checks the `release` image, tags each tested digest as `main`, tags the `release` image `promoted-<commit>` and keeps `release.json` | all of them, `ci-ok` included |

Only `images` waits for `guardrails`, and only the jobs that need the services wait for `images`. The infrastructure-only jobs (`checks`, `build-and-unit` and the integration matrix) start right away, so the wall time is the path through `guardrails`, `images` and the slowest stack job, plus the few seconds `ci-ok` takes.

## Guardrails before anything is published

`images` is the only job that writes to the registry on a pull request, and it used to start in the first second, alongside the secret scan. A commit with a key in the code had its 18 images built and published to GHCR, which is public, while `checks` was still looking for the key. Now `images` waits for `guardrails`, a job that starts no service container and finishes in about 20 s (18 s in run 49733699928, and 21 s when it failed in run 49733812216), and the jobs that publish nothing still wait for no one.

The job runs five steps, and `make guardrails` runs the same five, in the same order, on your machine:

| Step | What it stops |
|---|---|
| `scripts/secret-scan.sh --all` | a secret in any tracked file |
| `python3 scripts/ci-test-coverage.py` | a test project that no job runs, or one of the gates of the job graph being loosened (see "The pipeline guard") |
| `scripts/actionlint.sh` | an invalid workflow or a shell script with a mistake, in the workflows and in the composite actions |
| `scripts/compose-check.sh` | a compose file that doesn't resolve, the lab's (`infra/docker-compose.yml`) or the one the VPS runs (`deploy/vps/docker-compose.yml`) |
| `scripts/docs-check.sh` | a source of a public page that changed without the page being read again |

What `guardrails` guarantees is that nothing is published from a commit that fails one of these five checks. It doesn't wait for the tests: a `sha-<commit>` image is still published before the tests finish, which is why only `promote`, after everything is green, moves the `main` tag.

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

## Onboarding in one command

If you've just cloned the repository, `make lab` gets you a running lab with three demo banks and the console open at http://localhost:5173. It chains five steps, and each one also works on its own:

1. `make bootstrap` (`scripts/onboarding.py bootstrap`) creates `.env` from `.env.example` and fills the secrets the compose file requires with `${NAME:?}`: `PRIVACY_MASTER_KEY`, `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY` and `PASSWORD_PEPPER`. A secret that already has a value is never replaced, and a line that's missing from an older `.env` is appended at the end. When nothing is missing the file isn't even rewritten, so running it twice leaves `.env` byte for byte the same. No value is ever printed, and the file is created with mode 600. When an existing `.env` needs a new secret, the text goes to a temporary file that is created with mode 600 and only then replaces the old one, so the secret is never on disk under a looser mode the old file may have had.
2. `make doctor` checks curl, openssl, npm, Node 20 or newer, the `docker compose` v2 plugin and the Docker daemon, warns when Docker has less than 6 GiB, and holds each secret to the rule its service applies: the master key must decode to exactly 32 bytes, the pepper to at least 32, and the signing key and the BFF session key must be at least 32 bytes of text. When something fails, it tells you what and how to fix it.
3. `scripts/lab.sh` starts the infrastructure and every service the console calls (the same `up-checkout`, `up-transfers` and `up-ledger` targets CI uses), waits for each `/health` and for Mailpit, installs the console and the typed client when `node_modules` is missing, and starts Vite in the background, with its pid in `.lab/web.pid` and its log in `.lab/web.log`.
4. Then it runs `scripts/seed-demo.sh`, which goes through the three demo customers (`ana@uk.demo.test`, `bruno@us.demo.test` and `carla@br.demo.test`, listed once in `scripts/lib/demo-customers.sh`) one at a time. What decides that a customer is done is the ledger, not the account's existence: the script reads the account's version from `GET /accounts/{id}/ledger`, which comes from the event stream rather than the projection, and each of the five entries adds exactly one event. When all five are there, the customer is left as it is and the script says `already seeded, nothing written`. If the customer can't sign in yet, the script signs them up, or signs them up again when a previous run left the e-mail unconfirmed, which makes Identity revoke the old link and mail a new one, and confirms with the link Identity accepts. Then it opens the account if there isn't one and posts only the entries that are missing, starting from the first one the ledger doesn't show. Every write carries an `Idempotency-Key` derived from the customer's e-mail and the step, so a rerun that comes before the account list shows the new account replays the same opening key instead of opening a second account. A run that dies partway is finished by the next one, whether it died opening bruno's account or on ana's third entry, even after the idempotency keys have expired, and a customer that was already complete isn't touched. When a call fails, the message names the customer and the step that stopped, and a sign-in that is still rate limited after eight tries ends the seed with that reason instead of registering the customer again and blaming `DEMO_PASSWORD`. A wrong `DEMO_PASSWORD` stops the seed before any money moves, with a message that names the variable.
5. Finally, it signs each of the three customers in through the console itself, which means through the Vite proxy to the BFF and Identity, with the origin and the CSRF header a browser sends. The command only ends when all three get a 200; any other status, including `000` when the console doesn't answer, is printed with the customer's e-mail and fails the command. Identity allows ten sign-ins a minute from one address, and a quick second run goes past that, so a 429 makes both the seed and this check wait ten seconds and try again, up to eight times, instead of failing or signing the customer up again. It then writes the time to `.lab/ready-seconds`, opens the browser (outside CI) and prints the credentials. `make lab-stop` stops the console, after checking that the pid in `.lab/web.pid` still belongs to Vite, and `make down` stops the containers.

The tests in `tests/Scripts/test_onboarding.py` run in `checks` and cover `bootstrap` and `doctor`: a fresh clone gets every secret in a valid shape, a second run doesn't change a byte, a developer's own value survives, a missing line is appended exactly once, the output never carries a secret, and each length rule refuses the wrong value. `.env` is read the way compose reads it, so a quoted value, an `export ` prefix, an inline comment (a ` #` after an unquoted value, checked against `docker compose config`) and a repeated name, where the last line wins, are all understood, and the file is created with mode 600 from the start instead of being tightened after the secrets are written. `tests/Scripts/test_seed_demo.py` runs `seed-demo.sh` for real against a fake Identity, Accounts and Mailpit served over HTTP, and proves that a second run writes nothing, that it still writes nothing after the idempotency keys expire, that a rerun inside the projection lag replays the same keys, that a run that died opening bruno's account is finished by the next one without touching ana, that a run that died on ana's third entry is completed by the next one, even after the idempotency keys expired, that a rejected registration and an Accounts that doesn't answer are reported with the customer and the step instead of ending silently, that a sign-in rate limited on every try registers nobody again, that a customer left unconfirmed is confirmed with the new link, that a rate-limited sign-in is tried again, and that a wrong password moves no money. The same file proves that the console gate refuses ana alone, that it reports a console that doesn't answer as `000` instead of ending silently, and that `make lab-stop` leaves alone a process that reused the pid. A drift test reads `infra/docker-compose.yml` and fails when a `${NAME:?}` shows up that `bootstrap` doesn't know, so the README can't fall behind a new key again. Each of these tests was seen failing against deliberately broken code.

The `onboarding` job proves the whole command on every push. It starts from a fresh checkout, checks that there's no `.env`, no `node_modules` and no running container, runs `make lab` and writes the time to the run summary. Then it runs `make bootstrap` and `make lab` again and checks that the hash of `.env` didn't change, that the output says `already seeded, nothing written` for each of the three customers, that all three sign in through the console, and that the running console was reused. The first run must report three customers seeded and three sign-ins.

In run 49800806236, the first one where the job passed, `make lab` was ready 63 s after the fresh checkout: `.env` and `doctor` took under a second, the infrastructure and the twelve services answered `/health` at 52 s (with the images pulled in that window), the console was installed and up at 59 s, and the seed and the sign-in finished at 63 s. The second run finished in 4 s, generating no secret, seeding nothing and reusing the console. The whole job took 80 s from start to end. With the seed that writes each customer once and the gate on all three sign-ins, run 49822653425 measured 95 s for the first `make lab`: the twelve services answered at 78 s, the console was up at 88 s, the three customers were seeded by 94 s and signed in at 95 s, so the same steps took longer on a busier runner. Its second run took 54 s, and almost all of that is Identity's limit of ten sign-ins a minute: the seed waited five times ten seconds on a 429 before bruno could sign in, then wrote nothing for any customer. The whole job took 159 s.

CI doesn't prove everything, and here's what it leaves out:

- In CI the service images are pulled by the digest the `images` job published (`lab-stack` with `stack: images` only pins the digests and starts nothing). On a laptop the first run builds those images, so the CI time isn't what a first-time clone takes.
- A GitHub runner has more memory and a faster network than a typical 8 GB machine, and the time is measured once per run, with no repetition.
- No browser opens in CI. Signing in through the console's proxy proves the chain from Vite to the BFF, Identity and the seed, but not the screen; the `e2e` jobs cover the screen.
- The partial failures (a run that dies opening an account or on an entry, an unconfirmed e-mail, a rerun inside the projection lag, expired idempotency keys) are proven against the fake services in `tests/Scripts`, not against the real stack: the `onboarding` job only sees a clean first run and a second run.
- The command assumes the default ports are free. If something else holds 5173, or `.env` changes the ports, `make lab` waits on the defaults and fails naming the service that didn't answer.

## The pipeline guard

`scripts/ci-test-coverage.py` runs in `guardrails` and fails the run when one of these gates stops holding:

- a test project that needs infrastructure isn't run by any integration step;
- a job that starts the full stack, or only pins the images with `stack: images`, doesn't wait for `images` or doesn't pass the digests and the fork flag to `lab-stack`, so it would quietly go back to compiling;
- the `guardrails` job disappears or stops running the secret scan;
- `packages: write` shows up at the workflow level, or on a job that doesn't wait for `guardrails`, directly or through another job;
- `ci-ok` (or `docs-ok`) doesn't wait for some job other than the one that publishes, waits for the publishing job itself, has an `if:` other than `always()`, doesn't receive `toJSON(needs)` or runs anything besides `scripts/ci-ok.py`;
- any other job uses `always()`, `failure()`, `cancelled()` or `success()` in its own `if:`;
- `promote` (or the docs `deploy`) doesn't wait for every other job, the aggregate included, the `if:` of `promote` isn't exactly `github.event_name == 'push' && github.ref == 'refs/heads/main'`, or `promote` stops tagging the `release` image `promoted-<commit>` or fetching it back from the commit;
- a job or a step uses `continue-on-error`;
- the `concurrency` group of `ci.yml` doesn't include `${{ github.event_name }}`;
- a key under `jobs:` isn't one the guard can read as a job, or a job's `if:` or `needs:` takes more than one plain line.

The rule about status functions exists because an `always()`, `failure()` or `!cancelled()` in the `if:` would let `promote` run after a red job and tag an image that didn't pass as `main`. `ci-ok` is the only exception, and it publishes nothing. `continue-on-error`, in turn, would let a red job reach `ci-ok` as `success`.

Each gate has a test in `tests/Scripts/ci-guards.test.py` that breaks it in a copy of the workflow and expects the right message, and another test loosens the real `ci.yml` and `docs.yml`, one gate at a time, and expects the refusal. The guard reads the YAML with regular expressions, so it refuses whatever it can't read instead of guessing. A job id with a capital letter, an underscore or a comment after the colon (`web_bundle:`, `Licenses:`, `extra: # note`) wouldn't open a job of its own for the guard: its lines would be read as part of the job above, and no rule would see that `ci-ok` and `promote` don't wait for it. In the same way, an `if: >-` or an `if:` that carries on to the next line would hide an `always()` from the line the rule reads, and a `needs:` over several lines would hide the dependency. That's why every job key has to be lower case letters, digits and hyphens only, and each job keeps its `if:` and its `needs:` on a single line, which is how both workflows are already written. Package write is matched with any spacing or quoting, and `write-all` counts as package write, because it grants every scope.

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

- The third-party actions (`docker/setup-buildx-action@v3`, `docker/login-action@v3`, `docker/bake-action@v6`) are pinned by major version tag, not by commit SHA, in jobs that hold `packages: write`. A moved tag in the action's repository would change the code that runs with that token. `images.yml` on `main` already followed the same pattern.
- Every push to a pull request from this repository publishes 19 public images and the `release` image tagged `sha-<merge commit>` to GHCR, and nothing deletes them. A periodic cleanup of the versions that never became `main` or a version tag is still missing. The `promoted-<commit>` tags pile up too, one per promoted commit.
- The public console is built without the commerce screens, and the browser jobs test the default build. For the `console` image, CI checks files, headers and that those screens are absent from the bundle, not how it behaves in a browser.
- `images.yml` doesn't add the version tag to the `release` image.
- `fakeservicebus` is built twice per run, as explained in "Build once".
- The rule on `main` requires neither `ci-ok` nor `docs-ok`. Until the repository owner adds both to the ruleset, the aggregates report, but they don't stop a red pull request from being merged.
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
