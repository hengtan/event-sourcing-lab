---
title: API reference
lead: The contracts of all 11 services, generated from the code and paired with the examples these pages use.
sources:
  - contracts/openapi
  - contracts/errors/catalog.json
  - docs-site/openapi-examples
  - docs-site/content/manifest.json
---
Pick a service in the bar below to see every operation with its parameters, its responses and the error codes it can return. Every error, including the ones the framework returns by itself such as a missing token or an unknown route, comes back as `application/problem+json` with a stable code in `title`, and `contracts/errors/catalog.json` in the repository lists every one of those codes, generated from the code and checked on every push. The one exception is a request too malformed to parse, such as a header with a control character, which the web server rejects with an empty 400 before any service code runs. Requests you send from this page go through the gateway with your session cookie, not a bearer token. Operation names, field names and the labels inside the reference stay in English.
