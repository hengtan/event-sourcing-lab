using Lab.Application;
using Lab.Mongo;
using Lab.SharedKernel;
using Lab.TestSupport;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The key scoping against a real Mongo: two tenants with the same key get two documents, a document written before the scoping still
/// answers its own request, and a key in progress says how long its reservation still holds.
/// </summary>
public sealed class MongoIdempotencyScopeTests : IAsyncLifetime, IDisposable
{
    public sealed record ChargeCommand(string IdempotencyKey, int Amount) : ICommand<int>, IIdempotentCommand;

    private sealed class Charge : ICommandHandler<ChargeCommand, int>
    {
        public int Calls { get; private set; }

        public Task<Result<int>> HandleAsync(ChargeCommand command, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<Result<int>>(command.Amount * 10 + Calls);
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private readonly string _database = "lab_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly MongoClient _mongo = new(RequiresInfraFactAttribute.MongoConnection);
    private readonly Clock _clock = new(DateTimeOffset.UtcNow);

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _mongo.DropDatabaseAsync(_database);

    public void Dispose() => _mongo.Dispose();

    private MongoIdempotencyStore Store() => new(_mongo, _database, _clock);

    private static async Task<Result<int>> As(IdempotentCommandHandler<ChargeCommand, int> handler, string tenant, string caller, ChargeCommand command)
    {
        using var scope = IdempotencyScope.Begin();
        IdempotencyScope.OwnedBy(tenant, caller);
        return await handler.HandleAsync(command, CancellationToken.None);
    }

    [RequiresInfraFact(27017)]
    public async Task Two_tenants_with_the_same_key_each_get_their_own_document_and_result()
    {
        var charge = new Charge();
        var handler = new IdempotentCommandHandler<ChargeCommand, int>(charge, Store());

        var uk = await As(handler, "uk", "alice", new ChargeCommand("same", 1));
        var us = await As(handler, "us", "bob", new ChargeCommand("same", 2));
        var ukAgain = await As(handler, "uk", "alice", new ChargeCommand("same", 1));

        (uk.Value, us.Value, ukAgain.Value).ShouldBe((11, 22, 11));
        charge.Calls.ShouldBe(2);
        var ids = (await _mongo.GetDatabase(_database).GetCollection<BsonDocument>("idempotency")
            .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).Select(d => d["_id"].AsString).ToList();
        ids.Count.ShouldBe(2);
        ids.ShouldAllBe(id => id.EndsWith("|same", StringComparison.Ordinal));
        ids.ShouldContain(id => id.Contains("/uk/alice|", StringComparison.Ordinal));
        ids.ShouldContain(id => id.Contains("/us/bob|", StringComparison.Ordinal));
    }

    [RequiresInfraFact(27017)]
    public async Task A_document_written_before_the_scoping_replays_only_for_the_identical_request()
    {
        var charge = new Charge();
        var handler = new IdempotentCommandHandler<ChargeCommand, int>(charge, Store());
        (await handler.HandleAsync(new ChargeCommand("legacy", 3), CancellationToken.None)).Value.ShouldBe(31);

        var same = await As(handler, "uk", "alice", new ChargeCommand("legacy", 3));
        var other = await As(handler, "us", "bob", new ChargeCommand("legacy", 4));
        var sameAgain = await As(handler, "uk", "alice", new ChargeCommand("legacy", 3));

        (same.Value, other.Value, sameAgain.Value).ShouldBe((31, 42, 31));
        charge.Calls.ShouldBe(2);
    }

    [RequiresInfraFact(27017)]
    public async Task A_key_in_progress_reports_the_time_its_reservation_still_holds()
    {
        var store = Store();
        (await store.BeginAsync("scope", "busy", "h", CancellationToken.None)).State.ShouldBe(IdempotencyState.Started);
        _clock.Advance(TimeSpan.FromSeconds(10));

        var busy = await store.BeginAsync("scope", "busy", "h", CancellationToken.None);

        busy.State.ShouldBe(IdempotencyState.InProgress);
        busy.RetryAfter.ShouldBe(TimeSpan.FromSeconds(20));
    }
}
