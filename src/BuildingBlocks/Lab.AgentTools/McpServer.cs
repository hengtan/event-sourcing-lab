using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lab.AgentTools;

public sealed record McpTool(string Name, string Description, string RequiredScope, JsonObject InputSchema, Func<JsonObject, AgentPrincipal, CancellationToken, Task<string>> Run);

public sealed class ToolInputException(string message) : Exception(message);

public sealed class ToolForbiddenException(string message) : Exception(message);

public sealed class McpServer(IReadOnlyList<McpTool> tools, IAuditLog audit)
{
    public const string ProtocolVersion = "2025-06-18";

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;

    public async Task<string?> HandleAsync(string body, AgentPrincipal agent, CancellationToken ct)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            await LogAsync(agent, "(unparsable)", null, null, AuditOutcome.Error, "parse error", ct);
            return Error(null, ParseError, "Parse error");
        }

        if (parsed is not JsonObject request || request["method"]?.GetValue<string>() is not { } method)
        {
            await LogAsync(agent, "(invalid)", null, null, AuditOutcome.Error, "invalid request", ct);
            return Error(null, InvalidRequest, "Invalid request");
        }

        var id = request["id"]?.DeepClone();
        var parameters = request["params"] as JsonObject;
        switch (method)
        {
            case "initialize":
                await LogAsync(agent, method, null, null, AuditOutcome.Ok, null, ct);
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "lab-ledger-readonly", ["version"] = "1.0.0" },
                    ["instructions"] = "Read-only access to one tenant's ledger. Every call is audited.",
                });
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
                await LogAsync(agent, method, null, null, AuditOutcome.Ok, null, ct);
                return Result(id, new JsonObject
                {
                    ["tools"] = new JsonArray([.. tools.Where(t => agent.Has(t.RequiredScope)).Select(Describe)]),
                });
            case "tools/call":
                return await CallAsync(id, parameters, agent, ct);
            default:
                if (method.StartsWith("notifications/", StringComparison.Ordinal))
                {
                    await LogAsync(agent, method, null, null, AuditOutcome.Ok, null, ct);
                    return null;
                }

                await LogAsync(agent, method, null, null, AuditOutcome.Error, "method not found", ct);
                return Error(id, MethodNotFound, $"Method not found: {method}");
        }
    }

    private async Task<string> CallAsync(JsonNode? id, JsonObject? parameters, AgentPrincipal agent, CancellationToken ct)
    {
        var name = parameters?["name"]?.GetValue<string>();
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        var argumentText = arguments.ToJsonString();
        var tool = tools.FirstOrDefault(t => t.Name == name);
        if (tool is null)
        {
            await LogAsync(agent, "tools/call", name, argumentText, AuditOutcome.Error, "unknown tool", ct);
            return Error(id, InvalidParams, $"Unknown tool: {name}");
        }

        if (!agent.Has(tool.RequiredScope))
        {
            await LogAsync(agent, "tools/call", tool.Name, argumentText, AuditOutcome.Denied, $"missing scope {tool.RequiredScope}", ct);
            return Result(id, ToolResult($"forbidden: this agent lacks the scope {tool.RequiredScope}", isError: true));
        }

        try
        {
            var text = await tool.Run(arguments, agent, ct);
            await LogAsync(agent, "tools/call", tool.Name, argumentText, AuditOutcome.Ok, $"{text.Length} chars", ct);
            return Result(id, ToolResult(text, isError: false));
        }
        catch (ToolInputException ex)
        {
            await LogAsync(agent, "tools/call", tool.Name, argumentText, AuditOutcome.Error, $"invalid arguments: {ex.Message}", ct);
            return Result(id, ToolResult($"invalid_arguments: {ex.Message}", isError: true));
        }
        catch (ToolForbiddenException ex)
        {
            await LogAsync(agent, "tools/call", tool.Name, argumentText, AuditOutcome.Denied, ex.Message, ct);
            return Result(id, ToolResult($"forbidden: {ex.Message}", isError: true));
        }
        catch (LedgerReadException ex)
        {
            await LogAsync(agent, "tools/call", tool.Name, argumentText, AuditOutcome.Error, $"ledger answered {ex.Status}", ct);
            var text = ex.Status switch
            {
                404 => "not_found: the ledger has nothing by that id for this tenant",
                400 => "invalid_arguments: the ledger refused the arguments",
                _ => $"ledger_unavailable: the ledger answered {ex.Status}",
            };
            return Result(id, ToolResult(text, isError: true));
        }
    }

    private Task LogAsync(AgentPrincipal agent, string method, string? tool, string? arguments, string outcome, string? detail, CancellationToken ct) =>
        audit.AppendAsync(new AuditRecord(agent.AgentId, agent.Tenant, method, tool, arguments, outcome, detail), ct);

    private static JsonObject Describe(McpTool tool) => new()
    {
        ["name"] = tool.Name,
        ["description"] = tool.Description,
        ["inputSchema"] = tool.InputSchema.DeepClone(),
        ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["openWorldHint"] = false },
    };

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private static string Result(JsonNode? id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();
}
