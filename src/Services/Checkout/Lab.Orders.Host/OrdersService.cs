using Lab.SharedKernel;
using System.Text.Json;
using Lab.Checkout.Contracts;
using Lab.Choreography;
using Lab.Messaging;
using Lab.Postgres;
using Lab.Privacy;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Orders.Host;

public static class OrdersService
{
    public const string Name = "orders";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS orders (
            id uuid PRIMARY KEY, customer_id uuid NOT NULL, customer_email text NOT NULL, total numeric(14,2) NOT NULL,
            status text NOT NULL, reason text NULL, lines jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(
                configuration, Name, CheckoutTopics.Orders,
                [CheckoutTopics.Inventory, CheckoutTopics.Payments, CheckoutTopics.Invoices], Schema),
            routes => routes
                .On<StockRejected, CancelOrderOnStockRejected>(CheckoutEvents.StockRejected)
                .On<PaymentDeclined, CancelOrderOnPaymentDeclined>(CheckoutEvents.PaymentDeclined)
                .On<PaymentApproved, MarkOrderPaid>(CheckoutEvents.PaymentApproved)
                .On<InvoiceIssued, CompleteOrderOnInvoiceIssued>(CheckoutEvents.InvoiceIssued));
        services.AddPersonalDataProtection(PrivacyConfig.Read(configuration));
        services.AddSingleton<IOrderRepository, PostgresOrderRepository>();
        services.AddSingleton<PlaceOrder>();
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPost("/orders", async (HttpRequest http, PlaceOrderRequest body, PlaceOrder place, CancellationToken ct) =>
        {
            if (!http.Headers.TryGetValue("Idempotency-Key", out var key) || !Guid.TryParse(key, out var orderId))
            {
                return Results.Problem(
                    title: "Idempotency-Key must be a GUID",
                    detail: "The key becomes the order id, so a retried request returns the same order instead of creating another.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var placed = await place.ExecuteAsync(orderId, body, ct);
            return placed.IsFailure ? placed.Error.ToProblem() : Results.Accepted($"/orders/{orderId}", ToResponse(placed.Value));
        })
            .RequiresIdempotencyKey()
            .Produces<OrderResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithName("placeOrder");

        app.MapDelete("/customers/{customerId:guid}/personal-data", async (Guid customerId, IPersonalDataProtector protector, CancellationToken ct) =>
        {
            await protector.EraseAsync(customerId, ct);
            return Results.NoContent();
        })
            .Produces(StatusCodes.Status204NoContent)
            .WithName("erasePersonalData");

        app.MapGet("/orders/{id:guid}", async (Guid id, IOrderRepository orders, CancellationToken ct) =>
            await orders.GetAsync(id, ct) is { } order ? Results.Ok(ToResponse(order)) : Error.NotFound("order.not_found", $"Order '{id}' was not found.").ToProblem())
            .Produces<OrderResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithName("getOrder");
    }

    private static OrderResponse ToResponse(Order o) => new(o.Id, o.Status.ToString(), o.Reason, o.Total);
}

internal sealed class PostgresOrderRepository(PostgresSession session) : IOrderRepository
{
    public async Task<bool> TryAddAsync(Order order, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO orders (id, customer_id, customer_email, total, status, lines) " +
            "VALUES (@id, @customer, @email, @total, @status, CAST(@lines AS jsonb)) ON CONFLICT (id) DO NOTHING",
            ("id", order.Id), ("customer", order.CustomerId), ("email", order.CustomerEmail), ("total", order.Total),
            ("status", order.Status.ToString()), ("lines", JsonSerializer.Serialize(order.Lines, EventJson.Options)));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<Order?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var command = session.Command(
            "SELECT customer_id, customer_email, total, status, reason, lines FROM orders WHERE id = @id", ("id", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new Order(
            id, reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), Enum.Parse<OrderStatus>(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            JsonSerializer.Deserialize<List<OrderLine>>(reader.GetString(5), EventJson.Options)!);
    }

    public async Task<bool> TransitionAsync(Guid id, OrderStatus from, OrderStatus to, string? reason, CancellationToken ct)
    {
        await using var command = session.Command(
            "UPDATE orders SET status = @to, reason = COALESCE(@reason, reason) WHERE id = @id AND status = @from",
            ("id", id), ("from", from.ToString()), ("to", to.ToString()), ("reason", reason));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }
}
