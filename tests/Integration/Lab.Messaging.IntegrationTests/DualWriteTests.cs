using Lab.Postgres;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Messaging.IntegrationTests;

/// <summary>The three slides of the video, as running code: the bug, the phantom, and the outbox that fixes both.</summary>
public class DualWriteTests
{
    private sealed class CollectingPublisher : IMessagePublisher
    {
        public List<OutboxMessage> Delivered { get; } = [];

        public bool BrokerDown { get; set; }

        public Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            if (BrokerDown)
            {
                throw new InvalidOperationException("the process died before the broker got the message");
            }

            Delivered.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class MarkFailsOnce(IOutboxStore inner) : IOutboxStore
    {
        private bool _failed;

        public Task AddAsync(OutboxMessage message, CancellationToken ct) => inner.AddAsync(message, ct);

        public Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct) => inner.FetchPendingAsync(batchSize, ct);

        public Task MarkPublishedAsync(Guid id, CancellationToken ct)
        {
            if (_failed)
            {
                return inner.MarkPublishedAsync(id, ct);
            }

            _failed = true;
            throw new InvalidOperationException("process died after publishing, before marking");
        }
    }

    private static OutboxMessage Registered(Guid id) =>
        new(Guid.NewGuid(), "user.registered.v1", $$"""{"userId":"{{id}}"}""", id.ToString(), DateTimeOffset.UtcNow);

    private static async Task InsertUserAsync(NpgsqlDataSource ds, Guid id)
    {
        await using var command = ds.CreateCommand("INSERT INTO users (id, name) VALUES (@id, 'ana')");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertUserAsync(NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("INSERT INTO users (id, name) VALUES (@id, 'ana')", tx.Connection, tx);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    [RequiresInfraFact(5432)]
    public async Task Dual_write_bug_the_row_is_saved_and_the_message_is_lost_when_the_process_dies_between_the_two()
    {
        await using var pg = await PgSchema.CreateAsync();
        var publisher = new CollectingPublisher { BrokerDown = true };
        var id = Guid.NewGuid();

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await InsertUserAsync(pg.DataSource, id);
            await publisher.PublishAsync(Registered(id), default);
        });

        (await pg.CountAsync("users")).ShouldBe(1);
        publisher.Delivered.ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task Dual_write_phantom_publishing_first_announces_a_user_that_was_never_saved()
    {
        await using var pg = await PgSchema.CreateAsync();
        var publisher = new CollectingPublisher();
        var id = Guid.NewGuid();
        await InsertUserAsync(pg.DataSource, id);

        await publisher.PublishAsync(Registered(id), default);
        await Should.ThrowAsync<PostgresException>(() => InsertUserAsync(pg.DataSource, id));

        (await pg.CountAsync("users")).ShouldBe(1);
        publisher.Delivered.Count.ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Outbox_saves_the_row_and_the_message_in_one_transaction_so_a_crash_before_publishing_loses_nothing()
    {
        await using var pg = await PgSchema.CreateAsync();
        var outbox = new PostgresOutboxStore(pg.DataSource, TimeProvider.System);
        var publisher = new CollectingPublisher();
        var id = Guid.NewGuid();

        await new PostgresUnitOfWork(pg.DataSource).ExecuteAsync(async (tx, ct) =>
        {
            await InsertUserAsync(tx, id, ct);
            await outbox.AddAsync(Registered(id), ct);
        }, default);

        (await pg.CountAsync("users")).ShouldBe(1);
        (await outbox.FetchPendingAsync(10, default)).Count.ShouldBe(1);
        publisher.Delivered.ShouldBeEmpty();

        (await new OutboxProcessor(outbox, publisher).ProcessBatchAsync(10, default)).ShouldBe(1);

        publisher.Delivered.Count.ShouldBe(1);
        (await outbox.FetchPendingAsync(10, default)).ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task The_trace_context_is_stored_with_the_outbox_row_and_survives_until_the_relay_reads_it()
    {
        await using var pg = await PgSchema.CreateAsync();
        var outbox = new PostgresOutboxStore(pg.DataSource, TimeProvider.System);
        var id = Guid.NewGuid();
        string? staged;
        using (var request = new System.Diagnostics.Activity("request").Start())
        {
            var message = Registered(id);
            staged = message.TraceParent;
            await new PostgresUnitOfWork(pg.DataSource).ExecuteAsync(async (tx, ct) =>
            {
                await InsertUserAsync(tx, id, ct);
                await outbox.AddAsync(message, ct);
            }, default);
        }

        System.Diagnostics.Activity.Current = null;
        var relayed = (await outbox.FetchPendingAsync(10, default)).ShouldHaveSingleItem();

        staged.ShouldNotBeNull();
        relayed.TraceParent.ShouldBe(staged);
    }

    [RequiresInfraFact(5432)]
    public async Task Outbox_rolls_the_message_back_with_the_row_so_there_is_no_phantom()
    {
        await using var pg = await PgSchema.CreateAsync();
        var outbox = new PostgresOutboxStore(pg.DataSource, TimeProvider.System);
        var id = Guid.NewGuid();

        await Should.ThrowAsync<InvalidOperationException>(() => new PostgresUnitOfWork(pg.DataSource).ExecuteAsync(async (tx, ct) =>
        {
            await InsertUserAsync(tx, id, ct);
            await outbox.AddAsync(Registered(id), ct);
            throw new InvalidOperationException("business rule failed after the outbox write");
        }, default));

        (await pg.CountAsync("users")).ShouldBe(0);
        (await pg.CountAsync("outbox")).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task Writing_the_outbox_outside_a_transaction_is_refused()
    {
        await using var pg = await PgSchema.CreateAsync();
        var outbox = new PostgresOutboxStore(pg.DataSource, TimeProvider.System);

        await Should.ThrowAsync<InvalidOperationException>(() => outbox.AddAsync(Registered(Guid.NewGuid()), default));
        (await pg.CountAsync("outbox")).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task A_crash_between_publish_and_mark_redelivers_and_the_transactional_inbox_applies_the_effect_once()
    {
        await using var pg = await PgSchema.CreateAsync();
        var unitOfWork = new PostgresUnitOfWork(pg.DataSource);
        var outbox = new PostgresOutboxStore(pg.DataSource, TimeProvider.System);
        var publisher = new CollectingPublisher();
        var id = Guid.NewGuid();
        await unitOfWork.ExecuteAsync(async (tx, ct) =>
        {
            await InsertUserAsync(tx, id, ct);
            await outbox.AddAsync(Registered(id), ct);
        }, default);

        var relay = new OutboxProcessor(new MarkFailsOnce(outbox), publisher);
        await Should.ThrowAsync<InvalidOperationException>(() => relay.ProcessBatchAsync(10, default));
        await relay.ProcessBatchAsync(10, default);

        publisher.Delivered.Count.ShouldBe(2);
        publisher.Delivered.Select(m => m.Id).Distinct().Count().ShouldBe(1);

        var inbox = new PostgresInbox(pg.DataSource, unitOfWork);
        foreach (var message in publisher.Delivered)
        {
            await inbox.ProcessOnceAsync(message.Id, "welcome-email", async (tx, ct) =>
            {
                await using var effect = new NpgsqlCommand("INSERT INTO effects (message_id) VALUES (@id)", tx.Connection, tx);
                effect.Parameters.AddWithValue("id", message.Id);
                await effect.ExecuteNonQueryAsync(ct);
            }, default);
        }

        (await pg.CountAsync("effects")).ShouldBe(1);
        (await outbox.FetchPendingAsync(10, default)).ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task Inbox_registration_and_effect_commit_together_so_a_failed_effect_is_retried_not_skipped()
    {
        await using var pg = await PgSchema.CreateAsync();
        var inbox = new PostgresInbox(pg.DataSource, new PostgresUnitOfWork(pg.DataSource));
        var messageId = Guid.NewGuid();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            inbox.ProcessOnceAsync(messageId, "c", (_, _) => throw new InvalidOperationException("effect failed"), default));
        (await pg.CountAsync("inbox")).ShouldBe(0);

        var applied = await inbox.ProcessOnceAsync(messageId, "c", (_, _) => Task.CompletedTask, default);
        var duplicate = await inbox.ProcessOnceAsync(messageId, "c", (_, _) => Task.CompletedTask, default);

        applied.ShouldBeTrue();
        duplicate.ShouldBeFalse();
        (await pg.CountAsync("inbox")).ShouldBe(1);
    }
}
