# docs-site

The bilingual (pt-BR and en) documentation portal of the lab: guides with Docusaurus, the API reference with Scalar, and the tests that keep both honest. Nothing here edits `docs/`, `contracts/`, `tools/docs-visual/` or `infra/`: the build reads them.

## What is where

| Path | Role |
|---|---|
| `content/manifest.json` | The page list, groups, labels and service ports |
| `scripts/sync-docs.mjs` | Copies `docs/*.md` (Portuguese) and `translations/en/*.md` into the Docusaurus layout, rewrites links and image paths, builds the diagram gallery |
| `translations/en/` | English translations of the guides, with `sources.json` holding the hash of each Portuguese original (`npm run i18n:stamp` after reviewing a change) |
| `content/pt-BR`, `content/en` | Pages written for the portal (introduction, API guide, how this is tested) |
| `openapi-i18n/{en,pt-BR}/` | Summaries and descriptions of every operation, plus `_common.json` for the strings shared by all contracts |
| `openapi-examples/` | Request and response examples, merged into the contracts at build time |
| `scripts/build-openapi.mjs` | Merges contract, overlay and examples into `static/openapi/<locale>/<service>.json` |
| `src/` | Theme (the console palette, radius and Geist), the Scalar page and the card and icon components |
| `Dockerfile`, `deploy/` | Static image served by Caddy, and the edge snippet |
| `tests/` | See below |

## Commands

```bash
npm ci
npm run build          # sync, merge the OpenAPI, build both languages, write llms.txt and docs-index.json
npm run serve          # serves build/ at http://localhost:4180/docs/ and proxies /api/<service>/ to the local stack
npm run test:static    # parity, examples against schemas, diagrams, accents, no em dash (no stack needed)
npm run test:links     # crawl of build/: links, anchors, images
npm run test:examples  # examples executed against the stack
npm run test:snippets  # curl and TypeScript snippets of the guides executed against the stack
npm run test:contract  # Schemathesis against the stack
npx playwright test tests/e2e/a11y.spec.mjs --output=/tmp/pw-docs-a11y   # one spec file at a time
```

The stack tests need `make up-services up-transfers up-ledger` (the same stack as `make smoke`) and a `.env` with `AUTH_SIGNING_KEY`. `DOCS_SKIP_LIVE=1` skips them knowingly.

## Serve it under /docs of the public demo

`docker build -f docs-site/Dockerfile -t lab-docs .` (context is the repository root) makes an image that serves the site on port 8080 under `/docs/` with its own strict Content-Security-Policy. The policy allows the inline theme script by hash, and the hashes come from the build, so use the snippet generated for that image:

```bash
docker run --rm --entrypoint cat lab-docs /srv/docs/edge-snippet.caddy
```

Once the deploy work is finished, hook it in with three steps (this folder does not touch `infra/`, `deploy/` or the VPS):

1. Add a `docs` service to the VPS compose file, built from `docs-site/Dockerfile`, on the same internal network as `edge`, with a small memory cap (it is a static server).
2. Paste the generated snippet in the `edge` Caddyfile **before** the `@bff` handle. The `header` inside the handle replaces the strict policy of the console for `/docs` only; verified with a local Caddy that other paths keep the original policy.
3. Build with the public URL if it is not `https://lab.mocktstudio.com`: `--build-arg DOCS_URL=...`.

On the demo the Try it requests go to `/api/<service>/...` on the same origin, through the BFF and the browser session.

## GitHub Pages

`.github/workflows/docs.yml` builds the site with `DOCS_BASE_URL=/event-sourcing-lab/`, runs the static tests and the link check, and publishes it. The build, static tests and link check run on every push. The deploy job runs only when the repository variable `PAGES_ENABLED` is `true`: enable Pages with source "GitHub Actions" in the repository settings, then set that variable. On Pages there is no backend, so the Try it servers point at `http://localhost:<port>` (the local stack) through `DOCS_API_SERVERS=local`.

## For agents

`/llms.txt`, `/en/llms.txt` and `/docs-index.json` (under the base URL) list every guide and every operation with its summary and a link to the merged OpenAPI per language.

## Known limits

See `CONTRACT-FINDINGS.md` for what the contract tests found, and the end of the "How this is tested" page for what is not proved.
