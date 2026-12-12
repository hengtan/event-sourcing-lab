---
title: AgentTools
lead: A read-only MCP server that lets an AI agent look at the ledger, and leaves an audit trail.
sources:
  - docs/AGENTES.md
  - AGENTS.md
  - src/Services/AgentTools
---
## Fundamentals

AgentTools speaks MCP over HTTP at `POST /mcp`. It offers four tools: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance` and `get_ops_summary`. Each one needs its own scope, and all of them only read.

The ledger reader passes through a filter that throws on any method other than GET, before a request leaves the process.

## Implementation guide

A person with the operator role issues the agent token with `POST /agent-tokens`, naming the agent, the tenant, the scopes and a duration of at most 60 minutes. The token has its own audience and role, so other services refuse it, and `/mcp` refuses every platform token.

No tool takes a tenant argument. The tenant comes from the token.

## Events

Every request leaves an audit entry: who, which tenant, which method and tool, which arguments and which outcome (`ok`, `denied` or `error`). Each entry stores the hash of the previous one, and `GET /agent-audit` reports whether the chain is intact. The tool result is not stored, only its size.

## Errors and troubleshooting

A call without the scope answers `forbidden` and never reaches the ledger. A call without a token, or with a platform token, answers 401. The service refuses to start without a signing key.

## Scope and limits

The MCP subset was written by hand and was not tested with a third-party client. The chain reveals edits but does not prevent them. Tokens cannot be revoked before they expire, and there is no rate limit for agents.
