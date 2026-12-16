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

namespace Lab.Payments.Host;

public static class PaymentsService
{
    public const string Name = "payments";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS payments (
            id uuid PRIMARY KEY, order_id uuid NOT NULL UNIQUE, amount numeric(14,2) NOT NULL,
            status text NOT NULL, reason text NULL, created_at timestamptz NOT NULL DEFAULT now());
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(configuration, Name, CheckoutTopics.Payments, [CheckoutTopics.Inventory], Schema),
            routes => routes.On<StockReserved, ChargeOnStockReserved>(CheckoutEvents.StockReserved));
        services.AddSingleton<IPaymentRepository, PostgresPaymentRepository>();
        services.AddSingleton<IPaymentGateway>(_ => new LimitPaymentGateway(configuration.GetValue("Payments:Limit", 10_000m)));
    }

    private static void MapEndpoints(WebApplication app) =>
        app.MapGet("/payments/{orderId:guid}", async (Guid orderId, IPaymentRepository payments, CancellationToken ct) =>
            await payments.GetByOrderAsync(orderId, ct) is { } p
                ? Microsoft.AspNetCore.Http.Results.Ok(new PaymentResponse(p.OrderId, p.Id, p.Status.ToString(), p.Reason, p.Amount))
                : Error.NotFound("payment.not_found", $"No payment for order '{orderId}' yet.").ToProblem())
            .Produces<PaymentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireCustomer()
            .WithName("getPayment");
}

internal sealed class PostgresPaymentRepository(PostgresSession session) : IPaymentRepository
{
    public async Task<bool> TryAddAsync(Payment payment, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO payments (id, order_id, amount, status, reason) VALUES (@id, @order, @amount, @status, @reason) ON CONFLICT (order_id) DO NOTHING",
            ("id", payment.Id), ("order", payment.OrderId), ("amount", payment.Amount), ("status", payment.Status.ToString()), ("reason", payment.Reason));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<Payment?> GetByOrderAsync(Guid orderId, CancellationToken ct)
    {
        await using var command = session.Command("SELECT id, amount, status, reason FROM payments WHERE order_id = @order", ("order", orderId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Payment(reader.GetGuid(0), orderId, reader.GetDecimal(1), Enum.Parse<PaymentStatus>(reader.GetString(2)), reader.IsDBNull(3) ? null : reader.GetString(3))
            : null;
    }
}
