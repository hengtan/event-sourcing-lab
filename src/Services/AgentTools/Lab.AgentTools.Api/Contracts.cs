using Lab.AgentTools;

namespace Lab.AgentTools.Api;

public sealed record IssueAgentTokenRequest(string AgentId, string Tenant, string[] Scopes, int TtlMinutes);

public sealed record IssuedAgentToken(string Token, DateTimeOffset ExpiresAt);

public sealed record AuditView(bool ChainIntact, IReadOnlyList<AuditEntry> Entries);
