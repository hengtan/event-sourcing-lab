---
title: AgentTools
lead: A read-only MCP server that lets an AI agent look at the ledger and leaves an audit trail behind.
sources:
  - docs/AGENTES.md
  - docs/EXPLICAR-DIVERGENCIA.md
  - AGENTS.md
  - src/Services/AgentTools
  - src/BuildingBlocks/Lab.AgentTools
---
## Fundamentals

AgentTools speaks MCP over HTTP at `POST /mcp` and offers five tools: `get_wallet_balance`, `get_wallet_statement`, `get_trial_balance`, `get_ops_summary` and `explain_divergence`. Each one needs its own scope, and none of them writes.

`explain_divergence` explains one reconciliation divergence. It rebuilds the payout from its own events as of an instant or a stream revision, sums the clearing balance up to that instant, and adds the settlement journal or its absence, the bank line and a likely cause in plain language, such as a bank fee or a settlement webhook that never arrived. The cause is a rule-based hypothesis, and the answer says so.

On top of that, the ledger reader passes through a filter that throws on any method other than GET, before the request ever leaves the process, and an architecture test reads the compiled IL of `explain_divergence` and of the Ledger code behind it and fails if any path reaches a write.

## Implementation guide

A person with the operator role issues the agent token with `POST /agent-tokens`, naming the agent, the tenant, the scopes and a duration of at most 60 minutes. The token has its own audience and role, so other services refuse it, and in the same way `/mcp` refuses every platform token.

No tool takes a tenant argument, because the tenant always comes from the token, and `explain_divergence` denies a call that names a different one. It also refuses more than 50 events or a window longer than 72 hours, and it masks the customer, the destination and the bank transfer id.

## Events

Every request leaves an audit entry recording who called, for which tenant, which method and tool, with which arguments and with which outcome (`ok`, `denied` or `error`). Each entry stores the hash of the previous one, and `GET /agent-audit` tells you whether the chain is intact. The tool result itself is not stored, only its size.

## Errors and troubleshooting

A call without the right scope gets `forbidden` and never reaches the ledger, and a call without a token, or with a platform token, gets 401. The service also refuses to start without a signing key.

## Scope and limits

The MCP subset was written by hand and has not been tested with a third-party client. The hash chain reveals edits but cannot prevent them. Tokens cannot be revoked before they expire, and agents have no rate limit. The divergence cases with a bank line were tested against a scripted bank, not a real one, and the IL check only follows the lab's own code.
