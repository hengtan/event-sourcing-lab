---
title: Change policy
lead: How these pages stay accurate as the code changes.
sources:
  - AGENTS.md
  - docs/DOCUMENTACAO-VISUAL.md
---
Every page here lists the repository files it was written from, and a script records a fingerprint of those files. When one of them changes, the pre-commit hook refuses the commit and the build fails until someone reads the page and either confirms it is still right or edits it.

Contributors follow the same rule. A change to behavior or architecture updates every page whose sources changed, in both languages, within the same series of commits.

The API reference is generated from the contracts in the repository, so it always changes along with them.

The console screenshots on the home page follow the same rule. One command redraws them from the demo data the browser tests use, a fingerprint records every file of the console the captured screens and the shell around them run, and the build fails when one of those files changes after the capture. Third-party packages are pinned by the lockfile and are not part of it.

Every number on these pages comes from the repository and names its source. If a number cannot be traced to a file or a test run, it does not appear here.

The Updates page lists notable changes by date and area. Anything marked as not started is a known gap, not a promise.

Decisions are never rewritten once they stop holding. A decision that a later one replaces stays on the Decisions page, marked as superseded and linked to its successor, and each decision names the alternative it ruled out whenever the topic page does.

Every page also exists as Markdown at the same path, as `index.md`, with links, figures and examples already resolved. The Copy page button copies it, and `llms.txt` at the root of the docs lists every page in both languages along with the OpenAPI file of each service, so you can take a page into another tool without scraping it.
