using System.Text.Json.Nodes;

namespace Lab.AgentTools;

public sealed class LedgerReadException(int status) : Exception($"The ledger answered {status}.")
{
    public int Status { get; } = status;
}

public interface ILedgerReader
{
    Task<string> WalletAsync(string tenant, Guid customerId, string currency, CancellationToken ct);

    Task<string> StatementAsync(string tenant, Guid customerId, string currency, CancellationToken ct);

    Task<string> TrialBalanceAsync(string tenant, CancellationToken ct);

    Task<string> OpsSummaryAsync(string tenant, CancellationToken ct);

    Task<string> DivergenceEvidenceAsync(string tenant, DivergenceRequest request, CancellationToken ct);
}

public static class LedgerTools
{
    public static IReadOnlyList<McpTool> Create(ILedgerReader reader) =>
    [
        new McpTool(
            "get_wallet_balance",
            "Current balance of one customer's wallet in one currency, in minor units.",
            AgentScopes.BalanceRead,
            CustomerSchema(),
            (args, agent, ct) => reader.WalletAsync(agent.Tenant, Customer(args), Currency(args), ct)),
        new McpTool(
            "get_wallet_statement",
            "The journal lines that make up one customer's wallet, oldest first.",
            AgentScopes.StatementRead,
            CustomerSchema(),
            (args, agent, ct) => reader.StatementAsync(agent.Tenant, Customer(args), Currency(args), ct)),
        new McpTool(
            "get_trial_balance",
            "Whether the tenant's ledger balances, and the balance of every account.",
            AgentScopes.ReconciliationRead,
            EmptySchema(),
            (_, agent, ct) => reader.TrialBalanceAsync(agent.Tenant, ct)),
        new McpTool(
            "get_ops_summary",
            "How many reconciliation and operations items are open, by kind.",
            AgentScopes.ReconciliationRead,
            EmptySchema(),
            (_, agent, ct) => reader.OpsSummaryAsync(agent.Tenant, ct)),
        DivergenceTool.Create(reader),
    ];

    private static Guid Customer(JsonObject args) =>
        args["customerId"] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
            ? id
            : throw new ToolInputException("customerId must be a UUID.");

    private static string Currency(JsonObject args) =>
        args["currency"] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length == 3 && text.All(char.IsAsciiLetter)
            ? text.ToUpperInvariant()
            : throw new ToolInputException("currency must be a three letter code.");

    private static JsonObject CustomerSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["customerId"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
            ["currency"] = new JsonObject { ["type"] = "string", ["minLength"] = 3, ["maxLength"] = 3 },
        },
        ["required"] = new JsonArray("customerId", "currency"),
        ["additionalProperties"] = false,
    };

    private static JsonObject EmptySchema() => new() { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false };
}
