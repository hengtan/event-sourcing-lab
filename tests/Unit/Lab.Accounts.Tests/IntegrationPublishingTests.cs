using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Messaging;

namespace Lab.Accounts.Tests;

public class IntegrationPublishingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<OutboxMessage> Sent { get; } = [];

        public bool Fail { get; set; }

        public Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            if (Fail)
            {
                throw new InvalidOperationException("broker down");
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private static SubscribedEvent Sub(long position, Guid account, long revision, IDomainEvent e) =>
        new(position, StreamId.For("account", account), revision, e, EventMetadata.Empty);

    [Fact]
    public void Each_event_is_mapped_to_the_public_contract_with_the_domain_event_id()
    {
        var account = Guid.NewGuid();
        var deposited = new MoneyDeposited(Guid.NewGuid(), T0, 1_000_000, "BRL", "ref-1");

        var message = AccountIntegrationMapper.Map(Sub(7, account, 1, deposited))!;

        message.Id.ShouldBe(deposited.EventId);
        message.Type.ShouldBe(AccountEventTypes.MoneyDeposited);
        message.Key.ShouldBe(account.ToString());
        var envelope = JsonSerializer.Deserialize<AccountIntegrationEvent>(message.Payload, JsonSerializerOptions.Web)!;
        envelope.AccountId.ShouldBe(account);
        envelope.Version.ShouldBe(1);
        envelope.Data.GetProperty("amount").GetDecimal().ShouldBe(10_000m);
        envelope.Data.GetProperty("reference").GetString().ShouldBe("ref-1");
    }

    [Fact]
    public void The_public_contract_does_not_leak_internal_event_fields()
    {
        var opened = new AccountOpened(Guid.NewGuid(), T0, Guid.NewGuid(), Guid.NewGuid(), "BRL");

        var message = AccountIntegrationMapper.Map(Sub(1, opened.AccountId, 0, opened))!;

        var data = JsonDocument.Parse(message.Payload).RootElement.GetProperty("data");
        data.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["currency", "holderId"]);
    }

    [Fact]
    public async Task The_checkpoint_moves_only_after_the_broker_accepted_the_message()
    {
        var checkpoints = new InMemoryCheckpointStore();
        var publisher = new RecordingPublisher { Fail = true };
        var sut = new AccountsIntegrationPublisher(checkpoints, publisher);
        var account = Guid.NewGuid();
        var e = Sub(5, account, 0, new MoneyDeposited(Guid.NewGuid(), T0, 10_000, "BRL", null));

        await Should.ThrowAsync<InvalidOperationException>(() => sut.ApplyAsync(e, default));
        (await sut.GetCheckpointAsync(default)).ShouldBeNull();

        publisher.Fail = false;
        await sut.ApplyAsync(e, default);

        (await sut.GetCheckpointAsync(default)).ShouldBe(5);
        publisher.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_crash_between_publish_and_checkpoint_resends_the_same_message_id_for_the_consumer_to_dedupe()
    {
        var publisher = new RecordingPublisher();
        var account = Guid.NewGuid();
        var e = Sub(9, account, 0, new MoneyDeposited(Guid.NewGuid(), T0, 10_000, "BRL", null));

        await new AccountsIntegrationPublisher(new FailingCheckpoints(), publisher)
            .ApplyAsync(e, default).ContinueWith(_ => { }, TaskScheduler.Default);
        await new AccountsIntegrationPublisher(new InMemoryCheckpointStore(), publisher).ApplyAsync(e, default);

        publisher.Sent.Count.ShouldBe(2);
        publisher.Sent.Select(m => m.Id).Distinct().Count().ShouldBe(1);

        var inbox = new InMemoryInbox();
        var applied = 0;
        foreach (var message in publisher.Sent)
        {
            await inbox.RunOnceAsync(message.Id, "ledger-projection", () =>
            {
                applied++;
                return Task.CompletedTask;
            }, default);
        }

        applied.ShouldBe(1);
    }

    [Fact]
    public async Task A_failing_handler_forgets_its_inbox_entry_so_the_redelivery_is_processed()
    {
        var inbox = new InMemoryInbox();
        var id = Guid.NewGuid();
        var attempts = 0;

        await Should.ThrowAsync<InvalidOperationException>(() => inbox.RunOnceAsync(id, "c", () =>
        {
            attempts++;
            throw new InvalidOperationException("boom");
        }, default));
        await inbox.RunOnceAsync(id, "c", () =>
        {
            attempts++;
            return Task.CompletedTask;
        }, default);

        attempts.ShouldBe(2);
    }

    private sealed class FailingCheckpoints : Lab.Projections.ICheckpointStore
    {
        public Task<long?> GetAsync(string name, CancellationToken ct) => Task.FromResult<long?>(null);

        public Task SaveAsync(string name, long position, CancellationToken ct) => throw new InvalidOperationException("process died");

        public Task ResetAsync(string name, CancellationToken ct) => Task.CompletedTask;
    }
}
