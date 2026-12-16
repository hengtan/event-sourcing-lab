using Lab.SharedKernel;
using Lab.Checkout.Contracts;
using Lab.Choreography;
using Lab.Postgres;
using Lab.Auth;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Antifraud.Host;

public static class AntifraudService
{
    public const string Name = "antifraud";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS fraud_flags (order_id uuid PRIMARY KEY, reason text NOT NULL, score int NOT NULL);
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(configuration, Name, CheckoutTopics.Antifraud, [CheckoutTopics.Orders], Schema),
            routes => routes.On<OrderCreated, ScoreOrderOnCreated>(CheckoutEvents.OrderCreated));
        services.AddSingleton<IFraudFlagRepository, PostgresFraudFlagRepository>();
    }

    private static void MapEndpoints(WebApplication app) =>
        app.MapGet("/flags/{orderId:guid}", async (Guid orderId, IFraudFlagRepository flags, CancellationToken ct) =>
            await flags.GetAsync(orderId, ct) is { } f
                ? Microsoft.AspNetCore.Http.Results.Ok(new FraudFlagResponse(f.OrderId, f.Reason, f.Score))
                : Error.NotFound("fraud_flag.not_found", $"No fraud flag for order '{orderId}'.").ToProblem())
            .Produces<FraudFlagResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireCustomer()
            .WithName("getFraudFlag");
}

internal sealed class PostgresFraudFlagRepository(PostgresSession session) : IFraudFlagRepository
{
    public async Task AddAsync(FraudFlag flag, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO fraud_flags (order_id, reason, score) VALUES (@order, @reason, @score) ON CONFLICT (order_id) DO NOTHING",
            ("order", flag.OrderId), ("reason", flag.Reason), ("score", flag.Score));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<FraudFlag?> GetAsync(Guid orderId, CancellationToken ct)
    {
        await using var command = session.Command("SELECT reason, score FROM fraud_flags WHERE order_id = @order", ("order", orderId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new FraudFlag(orderId, reader.GetString(0), reader.GetInt32(1)) : null;
    }
}
