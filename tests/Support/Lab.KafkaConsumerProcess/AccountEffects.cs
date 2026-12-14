using Lab.Messaging;
using Lab.Postgres;
using Npgsql;

namespace Lab.KafkaConsumerProcess;

public sealed record AccountChanged(Guid AccountId, int Revision);

/// <summary>
/// The consumer under test, shared by the test process and the child process it kills: every delivery is recorded, and the effect
/// goes through the transactional inbox exactly as a choreographed service applies it.
/// </summary>
public static class AccountEffects
{
    public const string EventType = "account.changed.v1";

    public const string InboxConsumer = "account-effects";

    public const string Ddl = """
        CREATE TABLE account_effects (
            seq bigserial PRIMARY KEY,
            message_id uuid NOT NULL,
            account_id uuid NOT NULL,
            revision int NOT NULL,
            applied_by text NOT NULL);
        CREATE TABLE account_deliveries (
            seq bigserial PRIMARY KEY,
            message_id uuid NOT NULL,
            account_id uuid NOT NULL,
            revision int NOT NULL,
            delivered_to text NOT NULL);
        """;

    public static IMessageHandler Handler(NpgsqlDataSource dataSource, string instance, TimeSpan pace)
    {
        var inbox = new PostgresInbox(dataSource, new PostgresUnitOfWork(dataSource));
        var dispatcher = new EventDispatcherBuilder()
            .On<AccountChanged, ApplyEffect>(EventType)
            .Build(new Only(new ApplyEffect(instance, pace)));
        return new RecordDelivery(dataSource, instance, new TransactionalMessageHandler(inbox, dispatcher, InboxConsumer));
    }

    private sealed class Only(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }

    private sealed class ApplyEffect(string instance, TimeSpan pace) : IEventConsumer<AccountChanged>
    {
        public async Task HandleAsync(AccountChanged @event, ConsumedMessage message, CancellationToken ct)
        {
            var transaction = PostgresTransactionContext.Current
                ?? throw new InvalidOperationException("The effect must run inside the inbox transaction.");
            await using var insert = new NpgsqlCommand(
                "INSERT INTO account_effects (message_id, account_id, revision, applied_by) VALUES (@id, @account, @revision, @by)",
                transaction.Connection, transaction);
            insert.Parameters.AddWithValue("id", message.MessageId);
            insert.Parameters.AddWithValue("account", @event.AccountId);
            insert.Parameters.AddWithValue("revision", @event.Revision);
            insert.Parameters.AddWithValue("by", instance);
            await insert.ExecuteNonQueryAsync(ct);
            if (pace > TimeSpan.Zero)
            {
                await Task.Delay(pace, ct);
            }
        }
    }

    private sealed class RecordDelivery(NpgsqlDataSource dataSource, string instance, IMessageHandler inner) : IMessageHandler
    {
        public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            var e = System.Text.Json.JsonSerializer.Deserialize<AccountChanged>(message.Payload, EventJson.Options)
                ?? throw new InvalidOperationException($"Message {message.MessageId} has an empty payload.");
            await using (var insert = dataSource.CreateCommand(
                "INSERT INTO account_deliveries (message_id, account_id, revision, delivered_to) VALUES (@id, @account, @revision, @to)"))
            {
                insert.Parameters.AddWithValue("id", message.MessageId);
                insert.Parameters.AddWithValue("account", e.AccountId);
                insert.Parameters.AddWithValue("revision", e.Revision);
                insert.Parameters.AddWithValue("to", instance);
                await insert.ExecuteNonQueryAsync(ct);
            }

            await inner.HandleAsync(message, ct);
        }
    }
}

/// <summary>Once armed, lets the next effect commit and then hangs before the offset commit, so the process can be killed in that window.</summary>
public sealed class CrashAfterEffect(IMessageHandler inner, TextWriter signal) : IMessageHandler
{
    private volatile bool _armed;

    public void Arm() => _armed = true;

    public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
    {
        await inner.HandleAsync(message, ct);
        if (_armed)
        {
            await signal.WriteLineAsync($"crashed {message.MessageId}");
            await signal.FlushAsync(CancellationToken.None);
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        }
    }
}
