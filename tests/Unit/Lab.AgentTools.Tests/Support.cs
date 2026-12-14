using System.Text.Json.Nodes;
using Lab.AgentTools;

namespace Lab.AgentTools.Tests;

public sealed class Clock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class RecordingLedger : ILedgerReader
{
    public List<string> Calls { get; } = [];

    public Exception? Fail { get; set; }

    private Task<string> Answer(string call)
    {
        Calls.Add(call);
        return Fail is null ? Task.FromResult("{\"answer\":\"" + call + "\"}") : Task.FromException<string>(Fail);
    }

    public Task<string> WalletAsync(string tenant, Guid customerId, string currency, CancellationToken ct) => Answer($"wallet:{tenant}:{customerId}:{currency}");

    public Task<string> StatementAsync(string tenant, Guid customerId, string currency, CancellationToken ct) => Answer($"statement:{tenant}:{customerId}:{currency}");

    public Task<string> TrialBalanceAsync(string tenant, CancellationToken ct) => Answer($"trial:{tenant}");

    public Task<string> OpsSummaryAsync(string tenant, CancellationToken ct) => Answer($"ops:{tenant}");

    public string? Evidence { get; set; }

    public DivergenceRequest? LastDivergence { get; private set; }

    public Task<string> DivergenceEvidenceAsync(string tenant, DivergenceRequest request, CancellationToken ct)
    {
        LastDivergence = request;
        Calls.Add($"divergence:{tenant}");
        if (Fail is not null)
        {
            return Task.FromException<string>(Fail);
        }

        return Task.FromResult(Evidence ?? "{\"tenantId\":\"" + tenant + "\",\"kind\":\"None\",\"reference\":\"r\",\"bankStatement\":\"read\",\"payoutJournals\":[],\"clearingJournalsNearby\":[]}");
    }
}

public sealed class Rig
{
    public Rig()
    {
        Audit = new HashChainedAuditLog(Time);
        Server = new McpServer(LedgerTools.Create(Ledger), Audit);
    }

    public Clock Time { get; } = new(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero));

    public RecordingLedger Ledger { get; } = new();

    public HashChainedAuditLog Audit { get; }

    public McpServer Server { get; }

    public static AgentPrincipal Agent(string tenant = "uk", params string[] scopes) =>
        new("agent-7", tenant, new HashSet<string>(scopes.Length == 0 ? AgentScopes.All : scopes, StringComparer.Ordinal));

    public async Task<JsonNode> Call(string body, AgentPrincipal agent) =>
        JsonNode.Parse((await Server.HandleAsync(body, agent, default))!)!;

    public static string ToolCall(string name, string arguments, int id = 1) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"{name}\",\"arguments\":{arguments}}}}}";
}
