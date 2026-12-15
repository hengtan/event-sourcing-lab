using System.Text.Json.Nodes;
using Lab.AlertSink.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<AlertInbox>();
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/alerts", (JsonObject payload, string? route, AlertInbox inbox) =>
{
    var delivery = inbox.NextDelivery();
    var receiver = payload["receiver"]?.GetValue<string>();
    var groupKey = payload["groupKey"]?.GetValue<string>();
    foreach (var alert in payload["alerts"]?.AsArray() ?? [])
    {
        inbox.Add(new ReceivedAlert(
            DateTimeOffset.UtcNow,
            route ?? "unrouted",
            alert?["status"]?.GetValue<string>() ?? "unknown",
            alert?["labels"]?["alertname"]?.GetValue<string>() ?? "unknown",
            alert?["labels"]?["job"]?.GetValue<string>(),
            alert?["labels"]?["severity"]?.GetValue<string>(),
            alert?["annotations"]?["summary"]?.GetValue<string>(),
            delivery,
            receiver,
            groupKey));
    }

    return Results.Accepted();
});

app.MapGet("/alerts", (AlertInbox inbox) => Results.Ok(inbox.All()));

app.MapDelete("/alerts", (AlertInbox inbox) =>
{
    inbox.Clear();
    return Results.NoContent();
});

app.Run();

public partial class Program;
