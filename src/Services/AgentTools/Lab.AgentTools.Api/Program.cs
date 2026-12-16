using System.Net.Http.Headers;
using Lab.AgentTools;
using Lab.AgentTools.Api;
using Lab.Auth;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

var settings = AuthExtensions.SettingsFrom(builder.Configuration)
    ?? throw new InvalidOperationException("Auth:SigningKey is required. The agent tools never run without authentication.");
builder.Services.AddLabAuth(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AgentTokenService>();
builder.Services.AddSingleton<IAuditLog>(sp => new HashChainedAuditLog(sp.GetRequiredService<TimeProvider>(), builder.Configuration["AgentTools:AuditPath"]));
builder.Services.AddHttpClient<ILedgerReader, HttpLedgerReader>(c => c.BaseAddress = new Uri(builder.Configuration["Ledger:BaseUrl"] ?? "http://localhost:5089"))
    .AddHttpMessageHandler<GetOnlyHandler>();
builder.Services.AddTransient<GetOnlyHandler>();
builder.Services.AddSingleton(sp => new McpServer(LedgerTools.Create(sp.GetRequiredService<ILedgerReader>()), sp.GetRequiredService<IAuditLog>()));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.MapPost("/mcp", async (HttpContext http, AgentTokenService tokens, McpServer server, IAuditLog audit, CancellationToken ct) =>
{
    var header = http.Request.Headers.Authorization.ToString();
    var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : string.Empty;
    var agent = token.Length == 0 ? null : await tokens.ValidateAsync(token);
    if (agent is null)
    {
        await audit.AppendAsync(new AuditRecord("anonymous", null, "mcp", null, null, AuditOutcome.Denied, "missing or invalid agent token"), ct);
        http.Response.Headers.WWWAuthenticate = "Bearer";
        return Results.StatusCode(StatusCodes.Status401Unauthorized);
    }

    using var reader = new StreamReader(http.Request.Body);
    var reply = await server.HandleAsync(await reader.ReadToEndAsync(ct), agent, ct);
    return reply is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Content(reply, "application/json");
}).AllowAnonymous();

app.MapPost("/agent-tokens", async (IssueAgentTokenRequest body, HttpContext http, AgentTokenService tokens, IAuditLog audit, IConfiguration configuration, CancellationToken ct) =>
{
    var operatorId = http.User.Subject() ?? "unknown";
    if (!http.User.TenantAllows(configuration, body.Tenant))
    {
        await audit.AppendAsync(new AuditRecord(operatorId, body.Tenant, "agent-token.issue", null, null, AuditOutcome.Denied, "operator may not act for this tenant"), ct);
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "tenant.forbidden");
    }

    try
    {
        var issued = tokens.Issue(body.AgentId, body.Tenant, body.Scopes, TimeSpan.FromMinutes(body.TtlMinutes));
        await audit.AppendAsync(new AuditRecord(operatorId, body.Tenant, "agent-token.issue", null, $"{body.AgentId} [{string.Join(' ', body.Scopes)}] {body.TtlMinutes}m", AuditOutcome.Ok, null), ct);
        return Results.Ok(new IssuedAgentToken(issued.Value, issued.ExpiresAt));
    }
    catch (ArgumentException ex)
    {
        await audit.AppendAsync(new AuditRecord(operatorId, body.Tenant, "agent-token.issue", null, null, AuditOutcome.Error, ex.Message), ct);
        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "agent_token.invalid", detail: ex.Message);
    }
}).RequireStaff();

app.MapGet("/agent-audit", async (IAuditLog audit, CancellationToken ct) =>
    Results.Ok(new AuditView(await audit.VerifyAsync(ct), await audit.ReadAsync(ct)))).RequireStaff();

app.Run();

public partial class Program;
