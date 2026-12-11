# How this is tested

Every promise of this portal has a test that fails when it stops being true. The commands run inside `docs-site/`.

| What is promised | How it is proved | Command |
|---|---|---|
| The contract describes the real services | Schemathesis generates cases from the contracts and sends them to the real services | `npm run test:contract` |
| The examples in the reference are current | Every request and response example is validated against the schema and executed against the services | `npm run test:static` and `npm run test:examples` |
| The code snippets in the guides work | Blocks marked `test` (curl and the TypeScript client) run against the test stack | `npm run test:snippets` |
| No link or image is broken | The build fails on a broken link, and a crawl of the finished site checks links, anchors and images | `npm run build` and `npm run test:links` |
| Portuguese and English have the same content | Fails if a page, an operation, a code block or a diagram exists in one language and not in the other | `npm run test:static` |
| The interface is accessible and works | Playwright opens the portal, switches language, runs axe in light and dark and calls a service through Try it | `npm run test:e2e` |

## Contract against the implementation

Schemathesis reads `contracts/openapi/<service>.json` and tests every operation of the running service, with a customer token (or an operator token, for the ledger). SSE streams are left out because Schemathesis does not consume a continuous stream; the TypeScript client smoke covers them.

The result is honest, not clean. The deviations it found are in `docs-site/CONTRACT-FINDINGS.md`, and `tests/contract/known-findings.json` lists the known classes per service. The test fails when a new class appears and also when a known class stops appearing, so the file can never hide a fix.

## Executable examples

The examples live in `docs-site/openapi-examples/` and are merged into the contracts at build time, without editing the generated files. The test registers, confirms through Mailpit, logs in, renews the token, opens accounts, deposits and transfers, and compares every real answer with the documented example. A field that disappears, shows up or changes type breaks the test.

## Two real languages

Portuguese is the source of the guides, copied from `docs/` unchanged. English lives in `docs-site/translations/en/` and carries the hash of the original, and the build warns when the original changed after the translation. The API descriptions live in `docs-site/openapi-i18n/` in both languages, and a test requires every operation and every contract text to have a version in both.

## Limits of what is proved

- Try it in the portal is tested against the local services through a same-origin proxy. Against the public demo it depends on the BFF forwarding the calls, which is not tested here.
- The Scalar interface labels (buttons, section titles) are in English in both languages.
- Links to external sites are not followed; only links to files of this repository are checked.
