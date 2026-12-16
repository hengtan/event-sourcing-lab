# CI pipeline: build once, promote by digest

Read this page to see what each job in `.github/workflows/ci.yml` does and why it exists, how long the pipeline takes, and how it is designed so that the image that passed the tests is exactly the image the VPS runs. It also covers how a server fetches everything a release deploys on its own, what happens on a pull request from a fork, the script that stops CI from silently dropping tests, and the emergency path that builds on the VPS itself.

Portuguese original: [../PIPELINE-DE-CI.md](../PIPELINE-DE-CI.md)

## What has run and what is only written

Part of the pipeline only fires on a push to `main`, a `v*` tag, a pull request from a fork or a manual deploy, and not all of those have happened since each part was written. So it helps to keep what has been proven apart from what is still waiting for its first run:

| Part | Status |
|---|---|
| `images`, the stack jobs pulling by digest and `docs-image` against the `study` image | has run on pull requests from this repository, with the digests checked in the logs |
| `promote` (the `main` tag and `release.json`) | has run on `main` in runs 49692027374, 49693799292 and 49712617424 |
| The `console` and `release` images, fetched without credentials and checked in `docs-image` | have run on a pull request from this repository, in run 49733239639: `docs-image` fetched both without credentials and its three new steps passed |
| `promote` checking the `release` image, tagging it `promoted-<commit>` and fetching the release from the commit alone | written, not yet run: it only fires on a push to `main`. The same steps were rehearsed against a local registry, outside CI |
| A server fetching the release with `scripts/vps/fetch-release.sh` | has never run on the VPS, and no deploy uses what it fetches yet |
| Version tags through `images.yml` | written, not yet run: it only fires on a `v*` tag |
| The fork pull request path | written, not yet run: no fork has opened a pull request |
| The VPS deploy by digest (`scripts/deploy-vps.sh`) | written, not yet run against the server |

When each of these runs for the first time, this table changes along with the number of the run that proves it.

## The job graph

```text
images ──────────────┬─> contracts-and-front ─┐
                     ├─> e2e (3 shards) ──────┤
                     ├─> docs-live ───────────┤
                     └─> docs-image ──────────┤
checks ───────────────────────────────────────┤
build-and-unit ───────────────────────────────┼─> promote (push to main only)
integration (3 groups) ───────────────────────┘
```

| Job | Why it exists | Waits for |
|---|---|---|
| `images` | Builds the 16 service images, the public docs site (`docs`), the study edition (`study`) and the console (`console`) in a single `docker buildx bake` run, pushes them to GHCR tagged `sha-<commit>` and publishes the name to digest map. Once the map exists, it builds the `release` image, which carries `release.json` and the commit's deploy files | nothing |
| `checks` | Secret scan, the test coverage guard, the tests of the script that fetches a release, the demo seed, visual docs, alert and SLO rules, Kubernetes and KEDA manifests, Bicep and the docs portal build | nothing |
| `build-and-unit` | Builds the solution with warnings as errors, replays the corpus against the approved files, runs the unit tests and then the timing parity tests alone on the runner | nothing |
| `integration` | Three groups of integration tests against real infrastructure (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO and, in one group, Keycloak), with no service image, except the Service Bus simulator (see the exception below) | nothing |
| `contracts-and-front` | OpenAPI contracts up to date, the typed client, the front and the short session e2e against the running services | `images` |
| `e2e` | The browser end to end suite with accessibility checks, dealt out to three stacks | `images` |
| `docs-live` | The docs portal against the services (Schemathesis, examples, snippets, Try it) | `images` |
| `docs-image` | Serves the `study` image the VPS runs at `/estudo` and runs the navigation, language switch, security policy and axe tests on it; it also serves the `docs` image and checks the routes the VPS health check uses; finally it fetches the `release` image and the console without credentials, compares them with the commit and serves the console behind the Caddyfile of the same release | `images` |
| `promote` | Only on a push to `main`, after every other job passed: checks the `release` image, tags each tested digest as `main`, tags the `release` image `promoted-<commit>` and keeps `release.json` | all of them |

Only the jobs that need the services wait for `images`. The infrastructure-only jobs (`checks`, `build-and-unit` and the integration matrix) start right away, so the wall time is the `images` job plus the slowest stack job.

## Build once

Before this change, every stack job (`contracts-and-front`, the three `e2e` shards and `docs-live`) built the 12 service images on its own. In run 49672632812 on `main`, the `lab-stack` step that builds the images, boots the infrastructure and waits for every service took 115 to 145 s in each of those jobs; in run 49679478785, pulling by digest, the same step took 58 to 73 s. That was five identical builds of the same commit, and the VPS did a sixth.

Now `docker-bake.hcl` at the repository root describes every image. The 16 service targets come from the same `src/Services/Dockerfile`, whose build stage compiles the hosts in `Services.slnf` once, so the bake compiles once and each target copies its own output. `docs` comes from `docs-public/Dockerfile`, and `study` comes from `docs-site/Dockerfile` with the same arguments the VPS uses (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). `console` comes from `clients/web/Dockerfile`: a Node stage runs the same `scripts/vps/build-console.sh` the workstation uses for a deploy, so the console in the image is the public demo build, without the commerce screens and with the links to the documentation and to the demo guide. The final stage is `scratch` with the output in `/dist`, so the image runs nothing and only carries the console's files. Every image carries the OCI labels `org.opencontainers.image.source` and `org.opencontainers.image.revision`.

The cache lives in the GitHub Actions cache (`type=gha`). The compile stage goes into a `services` scope that only one target writes, so the 16 targets don't race on the same index, and each docs site has its own scope. A commit that doesn't touch `src/` reuses the whole compile.

The job ends with `images.json`, which maps each name to `ghcr.io/<owner>/<repo>/<name>@sha256:<digest>`. You get it as the job output, as the `images` artifact and in the run summary, and the job checks that the map has one entry for every bake target.

Only then does the job build the `release` image, in a second bake with a single target, because it needs the digests the first bake just pushed. It is also `scratch`, and under `/release` it carries `release.json` (the commit, the run and every image's digest), the whole `deploy/vps` directory (the compose file and the edge Caddyfile) and the `seed-demo.py`, `smoke-public.py` and `smoke-public.sh` scripts, all from the same commit. Its digest leaves the job in the `release` output, apart from the map, since an image can't list its own digest.

There is one exception, and it is deliberate. The checkout integration group still builds `fakeservicebus` on its own runner, while `images` also builds and pushes it. GitHub Actions only accepts `needs` on a whole job, not on one leg of a matrix, so making that group pull the digest would make all three integration groups wait for `images` and start about two minutes later. Since the simulator is test-only and never reaches the VPS, the double build stays, and it is the only one.

Nothing changes on a laptop without bake: `infra/docker-compose.yml` now has `image: ${LAB_IMAGE_<NAME>:-event-sourcing-lab-<service>}` on every built service, with a default equal to the name compose already gave it, and the `Makefile` uses `UP_BUILD ?= --build`. The `make up-*` targets keep building locally.

## Pull by digest

The `.github/actions/lab-stack` action takes the map in its `images` input and the fork flag in its `fork` input, both from `images`. If the map is empty on a run that isn't from a fork, the action fails instead of building, because a broken `images` job must not turn into a silent rebuild that keeps everything green; `docs-image` follows the same rule. With the map, the action checks that every reference is `ghcr.io/...@sha256:` with 64 hex digits, exports `LAB_IMAGE_<NAME>` and `UP_BUILD=--no-build` for the rest of the job, runs `docker compose pull` for the 12 services while the infrastructure boots, and checks service by service that the image compose resolves is the pinned reference and exists locally. After that, `make up-checkout up-transfers up-ledger` starts everything with `--no-build`, and even `make web-e2e-refresh`, which recreates Identity and the BFF at the end, uses the same images.

Each stack job logs lines like `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, which you can compare with the `images.json` of the same run to see that the tested digest is the built digest.

`docs-image` does the same for `study` and `docs`. It used to build the portal with the `/docs/` base, which runs nowhere, because on the VPS `/docs/` is the public site. Now the navigation and accessibility tests read `DOCS_PATH` (default `/docs`, as before, for local runs), and CI runs them against the `study` image served at `/estudo`, the same image the deploy uses.

`docs-image` is also where the `release` image and the `console` are proven before anything is promoted. It runs `scripts/vps/fetch-release.sh --image <digest>` with an empty Docker configuration, which means no credentials at all, the way a server would, and that only works when both packages are public. It then compares what came back with the checkout (`deploy/vps` and the three scripts byte for byte, and `release.json` against the map from `images`) and uses `docker compose config`, with every profile turned on, to check that the services the lab builds resolve to exactly the digests in the generated `images.env`. Finally it starts a `caddy:2-alpine` with the Caddyfile and the console of that same release, mounted as on the VPS, and checks that `index.html` has no inline script or style, that the security policy it serves is the one the console's tests pin in `clients/web/deploy/Caddyfile`, that assets come with an immutable cache header, that the bundle was built without the commerce screens, and that it carries the demo guide links `build-console.sh` bakes in. Swapping the console's `Dockerfile` for a build without that script made this last check fail.

## Promote

`promote` runs only on a push to `main` and depends on every other job. Its `if:` uses no status function, so the implicit `success()` applies, which means a failed, cancelled or skipped job anywhere blocks it. Before it touches any tag, it fetches the `release` image by the digest `images` published and checks that its `release.json` is for this commit and this run and lists exactly the tested digests; if anything differs, nothing is promoted. Then, for each image, it runs `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, which only adds the tag to the same manifest, and it checks with `imagetools inspect` that `main` points at the tested digest. The `release` image gets the `main` and `promoted-<commit>` tags the same way. Last, it fetches the release again, this time from the commit alone and without credentials, and compares it with the first fetch. The `release.json` that becomes the artifact is the one that came out of the image:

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

Permissions stay minimal. The whole workflow has `contents: read` and `packages: read`, and only `images` and `promote` get `packages: write`, because they are the two jobs that write to the registry.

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

## The pipeline guard

`scripts/ci-test-coverage.py` runs in `checks` and fails the run in two cases. The first one was already there: a test project that needs infrastructure and isn't run by any integration step. The second came with this change: a job that starts the full stack without waiting for `images` or without passing the digests and the fork flag to `lab-stack` (it would quietly go back to compiling), a `promote` that doesn't wait for every other job, a `promote` whose `if:` isn't exactly `github.event_name == 'push' && github.ref == 'refs/heads/main'`, and a `promote` that stops tagging the `release` image `promoted-<commit>` or stops fetching it back from the commit. The `if:` rule exists because an `always()`, `failure()` or `!cancelled()` in the `if:` would let `promote` run after a red job and tag an image that didn't pass as `main`. In a throwaway copy of the repository, changing the `if:` to `always() && ...` made the guard report it, and the real file passes with zero problems.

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

## Measured timings

Every number in this section comes from `gh run view` and uses a single method. A run's time goes from the run's `createdAt` to its `updatedAt`, and a job's time goes from the job's `startedAt` to its `completedAt`.

| Pipeline | Run | Run time | Note |
|---|---|---|---|
| Serial, one job after another | 49561679006 on `main` | 2,634 s (about 44 min) | the last successful run of the serial pipeline; `integration` alone took 2,294 s. The very last serial run, 49635181853, failed at 1,204 s |
| Parallel, each stack job building its own images | 49672632812 on `main` | 468 s | `contracts-and-front`, at 463 s, was the longest path |
| Build once and promote | 49677801736 on the pull request | 505 s | `images` at 126 s, `contracts-and-front` at 355 s after it |
| Build once and promote | 49679478785 on the pull request | 495 s | `images` at 155 s, `contracts-and-front` at 333 s after it |
| With the console in the bake and the `release` image | 49733239639 on the pull request | 641 s | `images` at 250 s, `contracts-and-front` at 360 s after it |

The run time got slightly worse, from 468 s to 495 to 505 s, and that's expected: the longest path is now `images` followed by the slowest stack job, and the compile that left the stack jobs came back, once, in `images`. The win is elsewhere. The stack jobs got shorter (in run 49679478785, `contracts-and-front` went from 463 s to 333 s, `docs-live` from 358 s to 259 s, the `e2e` shards from 299 to 388 s down to 245 to 263 s, and `docs-image` from 139 s to 85 s), the sum of every job fell from 3,154 s to 2,965 s in run 49677801736 and 2,884 s in run 49679478785 and, above all, there is now one artifact per commit, tested by the same digest the deploy will pull. With a cold cache, in this pipeline's first run (49676913767, cancelled after the step that followed it failed), the bake step took 228 s, so a commit that changes `src/` pays about 4 min in `images` before the stack jobs start.

Run 49733239639 was the first with the console in the bake and with the `release` image. The bake step took 199 s, the `release` image took 5 s, the three new `docs-image` steps added up to 6 s and the `fetch-release.sh` scenarios took 6 s in `checks`. One run can't separate the cost of the console from runner variance, so those 641 s don't say yet how much slower the pipeline got.
