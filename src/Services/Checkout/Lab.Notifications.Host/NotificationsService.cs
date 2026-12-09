using Lab.Checkout.Contracts;
using Lab.Choreography;
using Lab.Postgres;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Notifications.Host;

public static class NotificationsService
{
    public const string Name = "notifications";

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS notifications (
            id uuid PRIMARY KEY, order_id uuid NOT NULL, kind text NOT NULL, recipient text NOT NULL, body text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_notifications_order ON notifications (order_id);
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddChoreographyService(
            ChoreographyConfig.Read(configuration, Name, "notifications.events", [CheckoutTopics.Orders], Schema),
            routes => routes
                .On<OrderCompleted, NotifyOnOrderCompleted>(CheckoutEvents.OrderCompleted)
                .On<OrderCancelled, NotifyOnOrderCancelled>(CheckoutEvents.OrderCancelled));
        services.AddSingleton<INotificationRepository, PostgresNotificationRepository>();
    }

    private static void MapEndpoints(WebApplication app) =>
        app.MapGet("/notifications/{orderId:guid}", async (Guid orderId, INotificationRepository notifications, CancellationToken ct) =>
            Microsoft.AspNetCore.Http.Results.Ok((await notifications.ListByOrderAsync(orderId, ct))
                .Select(n => new NotificationResponse(n.OrderId, n.Kind, n.Recipient, n.Body))));
}

internal sealed class PostgresNotificationRepository(PostgresSession session) : INotificationRepository
{
    public async Task AddAsync(Notification notification, CancellationToken ct)
    {
        await using var command = session.Command(
            "INSERT INTO notifications (id, order_id, kind, recipient, body) VALUES (@id, @order, @kind, @recipient, @body)",
            ("id", notification.Id), ("order", notification.OrderId), ("kind", notification.Kind),
            ("recipient", notification.Recipient), ("body", notification.Body));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<Notification>> ListByOrderAsync(Guid orderId, CancellationToken ct)
    {
        await using var command = session.Command(
            "SELECT id, kind, recipient, body FROM notifications WHERE order_id = @order ORDER BY created_at", ("order", orderId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Notification>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new Notification(reader.GetGuid(0), orderId, reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }
}
