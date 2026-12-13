---
title: AgentTools
lead: A read-only MCP server that lets an AI agent look at the ledger and leaves an audit trail behind.
sources:
  - docs/AGENTES.md
  - AGENTS.md
  - src/Services/AgentTools
---
## Fundamentals

AgentTools speaks MCP over HTTP at `POST /mcp` and offers four tools: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance` and `get_ops_summary`. Each one needs its own scope, and none of them writes.

On top of that, the ledger reader passes through a filter that throws on any method other than GET, before the request ever leaves the process.

## Implementation guide

A person with the operator role issues the agent token with `POST /agent-tokens`, naming the agent, the tenant, the scopes and a duration of at most 60 minutes. The token has its own audience and role, so other services refuse it, and in the same way `/mcp` refuses every platform token.

No tool takes a tenant argument, because the tenant always comes from the token.

## Events

Every request leaves an audit entry recording who called, for which tenant, which method and tool, with which arguments and with which outcome (`ok`, `denied` or `error`). Each entry stores the hash of the previous one, and `GET /agent-audit` tells you whether the chain is intact. The tool result itself is not stored, only its size.

## Errors and troubleshooting

A call without the right scope gets `forbidden` and never reaches the ledger, and a call without a token, or with a platform token, gets 401. The service also refuses to start without a signing key.

## Scope and limits

The MCP subset was written by hand and has not been tested with a third-party client. The hash chain reveals edits but cannot prevent them. Tokens cannot be revoked before they expire, and agents have no rate limit.
