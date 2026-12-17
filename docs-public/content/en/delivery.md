---
title: From commit to production
lead: Follow one change from the commit to the public demo, see which gate stops what, how a bad release comes back on its own and which parts still wait for their first real run.
sources:
  - docs/en/CI-PIPELINE.md
  - docs/PIPELINE-DE-CI.md
  - docs/DEPLOY.md
  - .github/workflows/deploy.yml
  - scripts/cd-deploy.sh
  - scripts/vps/deploy-hook
  - docs/diagramas/fontes/delivery-pipeline.json
  - docs/diagramas/fontes/delivery-deploy.json
links:
  - CI pipeline in English | repo:docs/en/CI-PIPELINE.md
  - CI pipeline in Portuguese | repo:docs/PIPELINE-DE-CI.md
  - Deploy guide in English | repo:docs-site/translations/en/deploy.md
  - Deploy guide in Portuguese | repo:docs/DEPLOY.md
  - Decisions | decisions
  - Failures | failures
---
Use this page to see how a merged change reaches the public demo and what guarantees each step adds. The short version: every image is built once per commit, the tests run against those exact digests, a promote step on `main` records what passed, and the server deploys that record by itself, with a rollback by digest when the new release fails its smoke. The automatic deploy at the end of that path is ready but not enabled yet, and the table below says exactly what has run and what is only written.

## What has run and what is only written {#status}

A pipeline doc is only as useful as its honesty about which parts have actually executed, so here's the current state, with the run that proves each part when one exists.

| Part | Status |
|---|---|
| Guardrails, one build per commit, stack jobs on digests, signatures and `ci-ok` | run on every push and pull request |
| Promote on `main`, with the signature check, the `promoted-<commit>` tag and the release fetched from the commit alone | ran on `main` in run 49911782714 |
| The server hook that accepts only `deploy <sha>` and `status` | tested against a fake server in CI, not installed on the server yet |
| Deploy by digest on the server, its smoke and its rollback | tested against a fake server in CI, never run against the server |
| The deploy workflow that ships every green `main` | written, guarded and tested, inert until the owner finishes the one-time setup |

Until the first real run, the deploy is ready, not enabled, and the public demo can fall behind `main`.

## The path, gate by gate {#path}

@figure delivery-pipeline

Each gate waits for the one before it, which means a mistake stops the run as early and as cheaply as possible. The guardrails take seconds and reject a leaked secret, a loosened pipeline, an unpinned action or a deploy workflow that lost one of its rules before any image exists. Only then does a single bake build every image of the commit and push it as `sha-<commit>`, and every job that runs the services pulls those exact digests instead of building its own.

`ci-ok` turns the whole graph into one verdict: it's green only when every job before it succeeded, so a failed, cancelled or skipped job can't pass for a green one. On a push to `main`, promote runs last, checks that every digest was signed by this workflow for this commit and that the release record lists exactly what was tested, and only then tags the digests `main` and the release image `promoted-<commit>`. In run 49911782714 that whole graph took about 19 minutes from the push to the promoted release.

## The deploy workflow {#workflow}

The `deploy` workflow runs when `ci` completes on `main`, and its one job goes ahead only when that run succeeded and came from a push to this repository. Because promote needs every other job, a green push run on `main` is a promoted release, so the workflow has nothing left to check about the commit itself. You can also start it by hand from `main`, with an optional commit.

The job is short on purpose. It reads three secrets from the `production` environment, which only `main` can use: the deploy key, the server's host key and the target. It writes the key and the host key to files that live only for that step, sends `deploy <sha>` over SSH with strict host key checking against that pinned key, and then asks `status` to confirm that the server runs the commit and marked it proven. Every exit code of the hook becomes a named annotation on the run, so "rolled back", "on hold" and "not promoted" read as what they are instead of a bare number.

The workflow carries the hygiene a job next to a production key needs. Its only action is pinned by commit SHA, the checkout keeps no token, its permissions are `contents: read`, values reach the script through `env` and never through `${{ }}` inside it, and one concurrency group that never cancels a run in progress means two deploys never overlap. A guard in CI fails the build when any of these rules is loosened, and the whole workflow stays inert until the repository variable `LAB_CD` is set to `on`, so merging it created no deploy.

## On the server {#server}

@figure delivery-deploy

The key the workflow holds is installed on the server with a forced command, so whatever the client sends goes to the hook and nowhere else. The hook accepts exactly `deploy` followed by a full 40-character commit, or `status`, and rejects anything else with 64, a chained command included. For a deploy it checks for a hold file, takes a kernel lock, fetches `main` anonymously and rejects a commit that isn't on it, skips one older than the live release so a run finishing out of order can't roll production back, and fetches the promoted release image for that commit without credentials. A commit CI never promoted is rejected with 66.

The deploy itself runs detached from the SSH session, from the commit it deploys, so a cancelled runner can't stop it between the swap and the rollback. It pulls the tested digests, starts the stack without building anything, checks every container's hardening and runs the full public smoke against the public address.

## Rollback by digest {#rollback}

When a health check or the smoke fails after the swap, the deploy puts the previous release's digests and files back, starts them, runs that release's own smoke and ends with 2. The run in GitHub then shows "Rolled back" and turns red, while the server keeps serving the release that was live before. If even the previous release can't come back, the deploy ends with 3 and the run says a person is needed.

The rollback target only moves after a release passes its health checks and smoke, so a release nobody verified never becomes the place to go back to. Going back on purpose stays a workstation operation, because the automation key can only ask for the two requests above.

## Security model {#security}

The boundary that protects the server from a bad change is the protection of `main`, not the key. The deploy runs the code of the commit it deploys, as a user that can run Docker, so anyone who can merge to `main` can change what runs on the server. That's inherent to any continuous deployment, and it's why the deploy workflow won't run for a fork, a failed run or another branch.

What the forced command limits is a leaked key. Someone holding it can only ask the server to redeploy a commit that CI promoted on `main`, or ask for its status, and can't open a shell, forward a port or move production back to an older commit. The host key is pinned from a value checked on the server, so the runner never trusts a server on first use, and the repository and its packages are public, so the server needs no credential to fetch what it deploys.

## What stays manual {#manual}

Some steps stay with a person, on purpose:

- The one-time setup: installing the hook, generating the deploy key, adding it to the server with the forced command, creating the `production` environment with its three secrets and setting `LAB_CD`. The first automatic run is a manual dispatch, because the workflow has to be on `main` before it can fire.
- Going back on purpose, restoring a kept release and the emergency build on the server, which all need a key with a shell.
- Rotating the deploy key, which ends with the same negative test as the setup: the key must not be able to run anything but the hook.
- Publishing the docs alone, which still builds on the server under the same lock.

The full checklist for the setup and the first run lives in [the deploy page](repo:docs-site/translations/en/deploy.md).
