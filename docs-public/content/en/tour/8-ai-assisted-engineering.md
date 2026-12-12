---
title: AI-assisted engineering
short: AI-assisted engineering
lead: Rules that fail the build, and a read-only tool server with an audit trail.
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
An agent that edits this repository follows `AGENTS.md`: how to build and test, rules for money, security, style and when to stop and ask. Architecture tests, a secret scan in the pre-commit hook and in CI turn those rules into checks.

An agent that reads the running system uses an MCP server with four read-only tools. Its tokens are scoped, last at most 60 minutes and carry the tenant, so no tool takes a tenant as an argument.

Every call is written to a hash-chained audit log: who, which tool, which outcome. The result itself is not stored.
