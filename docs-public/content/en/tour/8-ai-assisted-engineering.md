---
title: AI-assisted engineering
short: AI-assisted engineering
lead: Rules that fail the build, plus a read-only tool server with an audit trail.
icon: agent
diagram: agent-guardrails
sources:
  - AGENTS.md
  - docs/AGENTES.md
  - docs/REVIEW-RULES.md
  - docs/diagramas/fontes/agent-guardrails.json
links:
  - AgentTools | area:agent-tools
  - Decision: read-only agent tools | decision:agent-tools
---
Any agent that edits this repository follows `AGENTS.md`, which covers how to build and test, the rules for money, security and style, and when to stop and ask. Architecture tests and a secret scan, run both in the pre-commit hook and in CI, turn those rules into checks.

An agent that reads the running system goes through an MCP server with five read-only tools, one of which explains a reconciliation discrepancy with the payout rebuilt as of the moment it appeared. Its tokens are scoped, last at most 60 minutes and carry the tenant, which is why no tool takes a tenant as an argument.

Every call is written to a hash-chained audit log that records who called, which tool and with what outcome. The result itself isn't stored.
