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

namespace Lab.Invoices.Host;

public static class InvoicesService
{
    public const string Name = "invoices";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS invoices (
            order_id uuid PRIMARY KEY, number text NOT NULL, amount numeric(14,2) NOT NULL, issued_at timestamptz NOT NULL DEFAULT now());
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(configuration, Name, CheckoutTopics.Invoices, [CheckoutTopics.Payments], Schema),
            routes => routes.On<PaymentApproved, IssueInvoiceOnPaymentApproved>(CheckoutEvents.PaymentApproved));
        services.AddSingleton<IInvoiceRepository, PostgresInvoiceRepository>();
        services.AddSingleton<IInvoiceIssuer, SequentialInvoiceIssuer>();
    }

    private static void MapEndpoints(WebApplication app) =>
        app.MapGet("/invoices/{orderId:guid}", async (Guid orderId, IInvoiceRepository invoices, CancellationToken ct) =>
            await invoices.GetByOrderAsync(orderId, ct) is { } i
                ? Microsoft.AspNetCore.Http.Results.Ok(new InvoiceResponse(i.OrderId, i.Number, i.Amount))
                : Error.NotFound("invoice.not_found", $"No invoice for order '{orderId}' yet.").ToProblem())
            .Produces<InvoiceResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireCustomer()
            .WithName("getInvoice");
}

internal sealed class PostgresInvoiceRepository(PostgresSession session) : IInvoiceRepository
{
    public async Task<bool> TryAddAsync(Invoice invoice, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO invoices (order_id, number, amount) VALUES (@order, @number, @amount) ON CONFLICT (order_id) DO NOTHING",
            ("order", invoice.OrderId), ("number", invoice.Number), ("amount", invoice.Amount));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<Invoice?> GetByOrderAsync(Guid orderId, CancellationToken ct)
    {
        await using var command = session.Command("SELECT number, amount FROM invoices WHERE order_id = @order", ("order", orderId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Invoice(orderId, reader.GetString(0), reader.GetDecimal(1)) : null;
    }
}
