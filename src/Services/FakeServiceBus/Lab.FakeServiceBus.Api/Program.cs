using Lab.ServiceBus.Simulated;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new ServiceBusEngine(
    sp.GetRequiredService<TimeProvider>(),
    TimeSpan.FromSeconds(builder.Configuration.GetValue("Bus:DuplicateWindowSeconds", 600))));

var app = builder.Build();
var bus = app.Services.GetRequiredService<ServiceBusEngine>();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPut("/topics/{topic}", (string topic) =>
{
    bus.EnsureTopic(topic);
    return Results.NoContent();
});

app.MapPut("/topics/{topic}/subscriptions/{subscription}", (string topic, string subscription, SubscriptionSettings? settings) =>
{
    try
    {
        bus.EnsureSubscription(topic, subscription, settings);
        return Results.NoContent();
    }
    catch (UnknownEntityException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});

app.MapPost("/topics/{topic}/messages", (string topic, PublishRequest request) =>
{
    try
    {
        return Results.Ok(new PublishResponse(bus.Publish(topic, request.Message, request.ScheduledFor)));
    }
    catch (UnknownEntityException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});

app.MapPost("/topics/{topic}/subscriptions/{subscription}/receive", async (string topic, string subscription, int? waitMs, CancellationToken ct) =>
{
    var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(Math.Clamp(waitMs ?? 0, 0, 10_000));
    try
    {
        while (true)
        {
            if (bus.Receive(topic, subscription) is { } received)
            {
                return Results.Ok(received);
            }

            if (DateTime.UtcNow >= until)
            {
                return Results.NoContent();
            }

            await Task.Delay(25, ct);
        }
    }
    catch (UnknownEntityException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (OperationCanceledException)
    {
        return Results.NoContent();
    }
});

app.MapPost("/locks/{token}/complete", (string token) => Settle(() => bus.Complete(token)));
app.MapPost("/locks/{token}/abandon", (string token) => Settle(() => bus.Abandon(token)));
app.MapPost("/locks/{token}/deadletter", (string token, DeadLetterRequest request) => Settle(() => bus.DeadLetter(token, request.Reason)));

app.MapGet("/topics/{topic}/log", (string topic) => Results.Ok(bus.Published(topic)));
app.MapDelete("/topics", (string prefix) => prefix.Length < 3 ? Results.BadRequest(new { error = "prefix must have at least 3 characters" }) : Results.Ok(new { deleted = bus.DeleteTopics(prefix) }));
app.MapGet("/_stats", () => Results.Ok(bus.Stats()));

app.Run();

static IResult Settle(Action action)
{
    try
    {
        action();
        return Results.NoContent();
    }
    catch (LockLostException)
    {
        return Results.StatusCode(StatusCodes.Status410Gone);
    }
}

public partial class Program;
