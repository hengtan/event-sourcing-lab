using Lab.SharedKernel;
using Lab.Checkout.Contracts;
using Lab.Choreography;
using Lab.Postgres;
using Lab.Auth;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Inventory.Host;

public static class InventoryService
{
    public const string Name = "inventory";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS stock (sku text PRIMARY KEY, available int NOT NULL CHECK (available >= 0));
        CREATE TABLE IF NOT EXISTS reservations (
            order_id uuid NOT NULL, sku text NOT NULL, quantity int NOT NULL, released boolean NOT NULL DEFAULT false,
            PRIMARY KEY (order_id, sku));
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(configuration, Name, CheckoutTopics.Inventory, [CheckoutTopics.Orders, CheckoutTopics.Payments], Schema),
            routes => routes
                .On<OrderCreated, ReserveStockOnOrderCreated>(CheckoutEvents.OrderCreated)
                .On<PaymentDeclined, ReleaseStockOnPaymentDeclined>(CheckoutEvents.PaymentDeclined));
        services.AddSingleton<IStockRepository, PostgresStockRepository>();
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPut("/stock/{sku}", async (string sku, SetStockRequest body, IStockRepository stock, CancellationToken ct) =>
        {
            if (body.Available < 0)
            {
                return Results.Problem(title: "stock.negative", detail: "Available cannot be negative.", statusCode: StatusCodes.Status400BadRequest);
            }

            await stock.SetAsync(sku, body.Available, ct);
            return Results.Ok(new StockResponse(sku, body.Available));
        })
            .Produces<StockResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireStaff()
            .WithName("setStock");

        app.MapGet("/stock/{sku}", async (string sku, IStockRepository stock, CancellationToken ct) =>
            await stock.GetAsync(sku, ct) is { } available ? Results.Ok(new StockResponse(sku, available)) : Error.NotFound("stock.not_found", $"Unknown sku '{sku}'.").ToProblem())
            .Produces<StockResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireCustomer()
            .WithName("getStock");
    }
}

internal sealed class PostgresStockRepository(PostgresSession session) : IStockRepository
{
    public async Task<IReadOnlyDictionary<string, int>> LockAsync(IReadOnlyCollection<string> skus, CancellationToken ct)
    {
        await using var command = session.Command("SELECT sku, available FROM stock WHERE sku = ANY(@skus) ORDER BY sku FOR UPDATE", ("skus", skus.ToArray()));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, int>();
        while (await reader.ReadAsync(ct))
        {
            result[reader.GetString(0)] = reader.GetInt32(1);
        }

        return result;
    }

    public async Task ReserveAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken ct)
    {
        foreach (var sku in lines.GroupBy(l => l.Sku))
        {
            var quantity = sku.Sum(l => l.Quantity);
            await using var take = session.Command("UPDATE stock SET available = available - @q WHERE sku = @sku", ("q", quantity), ("sku", sku.Key));
            await take.ExecuteNonQueryAsync(ct);
            await using var record = session.Command(
                "INSERT INTO reservations (order_id, sku, quantity) VALUES (@order, @sku, @q) ON CONFLICT DO NOTHING",
                ("order", orderId), ("sku", sku.Key), ("q", quantity));
            await record.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<bool> ReleaseAsync(Guid orderId, CancellationToken ct)
    {
        var released = new List<(string Sku, int Quantity)>();
        await using (var mark = session.Command(
            "UPDATE reservations SET released = true WHERE order_id = @order AND released = false RETURNING sku, quantity", ("order", orderId)))
        await using (var reader = await mark.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                released.Add((reader.GetString(0), reader.GetInt32(1)));
            }
        }

        foreach (var (sku, quantity) in released)
        {
            await using var give = session.Command("UPDATE stock SET available = available + @q WHERE sku = @sku", ("q", quantity), ("sku", sku));
            await give.ExecuteNonQueryAsync(ct);
        }

        return released.Count > 0;
    }

    public async Task SetAsync(string sku, int available, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO stock (sku, available) VALUES (@sku, @available) ON CONFLICT (sku) DO UPDATE SET available = EXCLUDED.available",
            ("sku", sku), ("available", available));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<int?> GetAsync(string sku, CancellationToken ct)
    {
        await using var command = session.Command("SELECT available FROM stock WHERE sku = @sku", ("sku", sku));
        return await command.ExecuteScalarAsync(ct) as int?;
    }
}
