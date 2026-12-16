# CI pipeline: build once, promote by digest

Read this page to see what each job in `.github/workflows/ci.yml` does and why it exists, how long the pipeline takes, and how the image that passed the tests is exactly the image the VPS runs. It also covers what happens on a pull request from a fork, the script that stops CI from silently dropping tests, and the emergency path that builds on the VPS itself.

Portuguese original: [../PIPELINE-DE-CI.md](../PIPELINE-DE-CI.md)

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
| `images` | Builds the 16 service images, the public docs site (`docs`) and the study edition (`study`) in a single `docker buildx bake` run, pushes them to GHCR tagged `sha-<commit>` and publishes the name to digest map | nothing |
| `checks` | Secret scan, the test coverage guard, the demo seed, visual docs, alert and SLO rules, Kubernetes and KEDA manifests, Bicep and the docs portal build | nothing |
| `build-and-unit` | Builds the solution with warnings as errors, replays the corpus against the approved files, runs the unit tests and then the timing parity tests alone on the runner | nothing |
| `integration` | Three groups of integration tests against real infrastructure (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO and, in one group, Keycloak), with no service image | nothing |
| `contracts-and-front` | OpenAPI contracts up to date, the typed client, the front and the short session e2e against the running services | `images` |
| `e2e` | The browser end to end suite with accessibility checks, dealt out to three stacks | `images` |
| `docs-live` | The docs portal against the services (Schemathesis, examples, snippets, Try it) | `images` |
| `docs-image` | Serves the `study` image the VPS runs at `/estudo` and runs the navigation, language switch, security policy and axe tests on it; it also serves the `docs` image and checks the routes the VPS health check uses | `images` |
| `promote` | Only on a push to `main`, after every other job passed: tags each tested digest as `main` and writes `release.json` | all of them |

Only the jobs that need the services wait for `images`. The infrastructure-only jobs (`checks`, `build-and-unit` and the integration matrix) start right away, so the wall time is the `images` job plus the slowest stack job.

## Build once

Before this change, every stack job (`contracts-and-front`, the three `e2e` shards and `docs-live`) built the 12 service images on its own, which cost 190 to 290 seconds per job on a 4 vCPU runner. That was five identical builds of the same commit, and the VPS did a sixth.

Now `docker-bake.hcl` at the repository root describes every image. The 16 service targets come from the same `src/Services/Dockerfile`, whose build stage compiles the hosts in `Services.slnf` once, so the bake compiles once and each target copies its own output. `docs` comes from `docs-public/Dockerfile`, and `study` comes from `docs-site/Dockerfile` with the same arguments the VPS uses (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). Every image carries the OCI labels `org.opencontainers.image.source` and `org.opencontainers.image.revision`.

The cache lives in the GitHub Actions cache (`type=gha`). The compile stage goes into a `services` scope that only one target writes, so the 16 targets don't race on the same index, and each docs site has its own scope. A commit that doesn't touch `src/` reuses the whole compile.

The job ends with `images.json`, which maps each name to `ghcr.io/<owner>/<repo>/<name>@sha256:<digest>`. You get it as the job output, as the `images` artifact and in the run summary, and the job checks that the map has one entry for every bake target.

Nothing changes on a laptop without bake: `infra/docker-compose.yml` now has `image: ${LAB_IMAGE_<NAME>:-event-sourcing-lab-<service>}` on every built service, with a default equal to the name compose already gave it, and the `Makefile` uses `UP_BUILD ?= --build`. The `make up-*` targets keep building locally.

## Pull by digest

The `.github/actions/lab-stack` action takes the map in its `images` input. With it, the action checks that every reference is `ghcr.io/...@sha256:` with 64 hex digits, exports `LAB_IMAGE_<NAME>` and `UP_BUILD=--no-build` for the rest of the job, runs `docker compose pull` for the 12 services while the infrastructure boots, and checks service by service that the image compose resolves is the pinned reference and exists locally. After that, `make up-checkout up-transfers up-ledger` starts everything with `--no-build`, and even `make web-e2e-refresh`, which recreates Identity and the BFF at the end, uses the same images.

Each stack job logs lines like `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, which you can compare with the `images.json` of the same run to see that the tested digest is the built digest.

`docs-image` does the same for `study` and `docs`. It used to build the portal with the `/docs/` base, which runs nowhere, because on the VPS `/docs/` is the public site. Now the navigation and accessibility tests read `DOCS_PATH` (default `/docs`, as before, for local runs), and CI runs them against the `study` image served at `/estudo`, the same image the deploy uses.

## Promote

`promote` runs only on a push to `main` and depends on every other job, so a failure anywhere blocks it. For each image it runs `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, which only adds the tag to the same manifest, and it checks with `imagetools inspect` that `main` points at the tested digest. Then it writes `release.json`:

```json
{
  "commit": "<commit sha>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

`release.json` is kept as the run's `release` artifact for 90 days and in the run summary. It isn't a GitHub release on purpose: a release creates a git tag for every commit on `main` and needs `contents: write`, while the artifact needs read access only. The durable record is GHCR itself, because every image keeps its `sha-<commit>` tag after the artifact expires.

Permissions stay minimal. The whole workflow has `contents: read` and `packages: read`, and only `images` and `promote` get `packages: write`, because they are the two jobs that write to the registry.

## Version tags

`images.yml` doesn't build anything anymore. On a `v*` tag it finds the successful CI run on `main` for the tagged commit, downloads that run's `release.json` and adds the version tag and `latest` to the same digests, checking each one. If the commit never passed CI on `main`, the workflow stops and says so, so a version never points at an untested image. It stays separate from `ci.yml` because it reacts to a different event and needs `actions: read` to read the artifact.

## Pull requests from forks

A pull request from a fork gets a token that can't write packages, so `images` would have nowhere to push. The job's first step compares `github.event.pull_request.head.repo.full_name` with `github.repository` and, when they differ, ends without building and with an empty output. `lab-stack` reads an empty map as "build here" and falls back to the old behavior with the parallel build on the runner, and `docs-image` builds `study` and `docs` from the same `docker-bake.hcl`. A fork's run is slower, but it doesn't fail on permissions.

## The pipeline guard

`scripts/ci-test-coverage.py` runs in `checks` and fails the run in two cases. The first one was already there: a test project that needs infrastructure and isn't run by any integration step. The second came with this change: a job that starts the full stack without waiting for `images` or without passing the digests to `lab-stack` (it would quietly go back to compiling), and a `promote` that doesn't wait for every other job.

## Deploying to the VPS

`scripts/deploy-vps.sh` pulls by digest by default:

1. It resolves the release. Without `LAB_RELEASE`, it takes the latest successful CI run for a push to `main`, through `gh run list`. With `LAB_RELEASE=<sha>`, it takes that commit's successful run and stops if there isn't one.
2. It downloads that run's `release.json` with `gh run download`. If the artifact has expired, it reads the digests of the `sha-<commit>` tags with `docker buildx imagetools inspect`.
3. It writes `LAB_IMAGE_ACCOUNTS`, `LAB_IMAGE_IDENTITY`, `LAB_IMAGE_TRANSFERS`, `LAB_IMAGE_BFF`, `LAB_IMAGE_DOCS` and `LAB_IMAGE_STUDY` to `$LAB_DIR/images.env` on the server, never to git, all as `name@sha256:`.
4. It runs `docker compose pull` and `up -d --no-build`. `deploy/vps/docker-compose.yml` reads those variables and falls back to `lab/<name>:local` without them.

The health waits, the seed, the Caddy block and the smoke test stay the same. The `compose` helper in `scripts/vps/lib.sh` loads `images.env` before every command, so `reset-vps.sh` and the seed use the same digests.

If the GHCR packages are private, the VPS's anonymous pull fails. The script recognizes the answer (`denied`, `unauthorized` and the like) and stops with the two ways out, without printing any secret: make the packages public in the GitHub package settings, or run `docker login ghcr.io` on the VPS with a token that has only `read:packages`. The script never creates a token.

The emergency path is still there. With `LAB_BUILD_ON_VPS=1`, the deploy deletes `images.env` and builds on the VPS as before, one image at a time under `nice` and `ionice`. `scripts/deploy-docs-vps.sh`, which publishes only the two docs editions by building them on the server, drops `LAB_IMAGE_DOCS` and `LAB_IMAGE_STUDY` from `images.env` so the image it just built is the one that starts.

## Measured timings

| Pipeline | Wall time | Note |
|---|---|---|
| Serial, one job after another | about 44 min | the sum of the jobs, before parallelization |
| Parallel, each stack job building its own images | about 7 to 8 min | run 49672632812 on `main`: 468 s, with `contracts-and-front` at 463 s as the longest path |
| Build once and promote | about 8 min | run 49677801736 on the pull request: 485 s from the first job to the last, with `images` at 126 s (warm cache) and `contracts-and-front` at 355 s after it |

The wall time stayed about the same, and that's expected: the longest path is now `images` followed by the slowest stack job, and the compile that left the stack jobs came back, once, in `images`. The win is elsewhere. The stack jobs got shorter (`contracts-and-front` from 463 s to 355 s, `docs-live` from 358 s to 266 s, the `e2e` shards from 299 to 388 s down to 255 to 316 s, and `docs-image` from 139 s to 73 s), the sum of every job fell from 3,154 s to 2,965 s and, above all, there is now one artifact per commit, tested and deployed by the same digest. With a cold cache, as in this pipeline's first run, the bake took about 3 min 50 s, so a commit that changes `src/` pays that time in `images` before the stack jobs start.
