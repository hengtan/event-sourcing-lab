---
title: Change policy
lead: How these pages stay true when the code changes.
sources:
  - AGENTS.md
  - docs/DOCUMENTACAO-VISUAL.md
---
Every page here lists the repository files it was written from. A script records a fingerprint of those files. When one of them changes, the build fails until someone reads the page and confirms it is still right, or edits it.

The rule for contributors is the same: a change to behavior or architecture updates the page whose sources changed, in both languages, in the same commit series.

The API reference is generated from the contracts in the repository, so it changes with them.

Numbers on these pages come from the repository and name their source. When a number cannot be traced to a file or a test run, it is not on the page.

The Updates page lists notable changes by date and area. Items marked as not started are known gaps, not promises.
