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

Every number on these pages comes from the repository and names its source. If a number cannot be traced to a file or a test run, it does not appear here.

The Updates page lists notable changes by date and area. Anything marked as not started is a known gap, not a promise.
