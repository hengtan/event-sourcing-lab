using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lab.Banking;
using Lab.FakeBank.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<FakeBankEngine>();
builder.Services.AddSingleton<IWebhookSink, HttpWebhookSink>();
builder.Services.AddHttpClient(HttpWebhookSink.ClientName);
builder.Services.AddSingleton<WebhookDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookDispatcher>());
builder.Services.ConfigureHttpJsonOptions(o =>
{
    foreach (var converter in BankJson.Options.Converters)
    {
        o.SerializerOptions.Converters.Add(converter);
    }
});

var app = builder.Build();
var apiKey = app.Configuration["Bank:ApiKey"] ?? "dev-bank-key";

bool Authorized(HttpContext http) =>
    http.Request.Headers.TryGetValue("X-Api-Key", out var given)
    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given.ToString()), Encoding.UTF8.GetBytes(apiKey));

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/transfers", (BankTransferRequest request, HttpContext http, FakeBankEngine bank) =>
{
    if (!Authorized(http))
    {
        return Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    bank.CountRequest();
    if (bank.Roll(bank.Chaos.FailBeforeRate))
    {
        return Results.Json(new { code = "bank.unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var outcome = bank.Create(request);
    switch (outcome.Kind)
    {
        case CreateKind.Rejected:
            return Results.Json(new { code = outcome.Code }, statusCode: StatusCodes.Status422UnprocessableEntity);
        case CreateKind.Conflict:
            return Results.Json(new { code = outcome.Code }, statusCode: StatusCodes.Status409Conflict);
    }

    if (bank.Roll(bank.Chaos.TimeoutAfterRate))
    {
        return Results.Json(new { code = "bank.timeout" }, statusCode: StatusCodes.Status504GatewayTimeout);
    }

    return Results.Json(bank.Describe(outcome.Record!), statusCode: outcome.Kind == CreateKind.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
});

app.MapGet("/transfers/{reference}", (string reference, HttpContext http, FakeBankEngine bank) =>
    !Authorized(http) ? Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized)
        : bank.Find(reference) is { } found ? Results.Ok(found) : Results.Json(new { code = "bank.not_found" }, statusCode: StatusCodes.Status404NotFound));

app.MapGet("/statement", (HttpContext http, FakeBankEngine bank) =>
{
    if (!Authorized(http))
    {
        return Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    bank.CountRequest();
    return bank.Roll(bank.Chaos.FailBeforeRate)
        ? Results.Json(new { code = "bank.unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
        : Results.Ok(bank.Statement());
});

PaymentsV2.Map(app, apiKey);

app.MapPost("/_chaos", (ChaosSettings settings, HttpContext http, FakeBankEngine bank) =>
{
    if (!Authorized(http))
    {
        return Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    bank.Configure(settings);
    return Results.Ok(settings);
});

app.MapGet("/_stats", (HttpContext http, FakeBankEngine bank) =>
    Authorized(http) ? Results.Ok(bank.Stats()) : Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized));

app.MapPost("/_flush", async (HttpContext http, WebhookDispatcher dispatcher, CancellationToken ct) =>
    Authorized(http) ? Results.Ok(new { delivered = await dispatcher.RoundAsync(ct) }) : Results.Json(new { code = "bank.unauthorized" }, statusCode: StatusCodes.Status401Unauthorized));

app.Run();

