using Lab.Application;
using Lab.InMemory;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public sealed record PayCommand(string IdempotencyKey, int Amount) : ICommand<int>, IIdempotentCommand;

public sealed class CountingPayHandler : ICommandHandler<PayCommand, int>
{
    public int Calls { get; private set; }

    public Task<Result<int>> HandleAsync(PayCommand command, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult<Result<int>>(command.Amount < 0 ? Error.Validation("neg", "negative") : command.Amount * 2);
    }
}

public class IdempotencyTests
{
    [Fact]
    public async Task Same_key_runs_the_handler_once_and_replays_the_result()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        var first = await handler.HandleAsync(new PayCommand("k1", 5), CancellationToken.None);
        var second = await handler.HandleAsync(new PayCommand("k1", 5), CancellationToken.None);

        inner.Calls.ShouldBe(1);
        first.Value.ShouldBe(10);
        second.Value.ShouldBe(10);
    }

    [Fact]
    public async Task A_replay_marks_the_request_scope_and_a_first_run_does_not()
    {
        var handler = new IdempotentCommandHandler<PayCommand, int>(new CountingPayHandler(), new InMemoryIdempotencyStore());

        using var firstScope = IdempotencyScope.Begin();
        await handler.HandleAsync(new PayCommand("r1", 5), CancellationToken.None);
        firstScope.Replayed.ShouldBeFalse();

        using var secondScope = IdempotencyScope.Begin();
        await handler.HandleAsync(new PayCommand("r1", 5), CancellationToken.None);
        secondScope.Replayed.ShouldBeTrue();
    }

    [Fact]
    public async Task Different_keys_run_independently()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        await handler.HandleAsync(new PayCommand("a", 1), CancellationToken.None);
        await handler.HandleAsync(new PayCommand("b", 1), CancellationToken.None);

        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Failures_are_not_cached_so_the_client_can_retry()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        var first = await handler.HandleAsync(new PayCommand("k", -1), CancellationToken.None);
        var second = await handler.HandleAsync(new PayCommand("k", -1), CancellationToken.None);

        first.IsFailure.ShouldBeTrue();
        second.IsFailure.ShouldBeTrue();
        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_payload_is_rejected()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        await handler.HandleAsync(new PayCommand("k", 5), CancellationToken.None);
        var reuse = await handler.HandleAsync(new PayCommand("k", 999), CancellationToken.None);

        reuse.Error.Code.ShouldBe("idempotency.key_reuse");
        inner.Calls.ShouldBe(1);
    }

    private static async Task<Result<int>> AsOwner(IdempotentCommandHandler<PayCommand, int> handler, string tenant, string caller, PayCommand command)
    {
        using var scope = IdempotencyScope.Begin();
        IdempotencyScope.OwnedBy(tenant, caller);
        return await handler.HandleAsync(command, CancellationToken.None);
    }

    [Fact]
    public async Task Two_tenants_with_the_same_key_and_the_same_body_each_get_their_own_write()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        (await AsOwner(handler, "uk", "alice", new PayCommand("k", 5))).Value.ShouldBe(10);
        (await AsOwner(handler, "us", "alice", new PayCommand("k", 5))).Value.ShouldBe(10);

        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Two_callers_with_the_same_key_and_a_different_body_do_not_block_each_other()
    {
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, new InMemoryIdempotencyStore());

        (await AsOwner(handler, "uk", "alice", new PayCommand("k", 5))).Value.ShouldBe(10);
        (await AsOwner(handler, "uk", "bob", new PayCommand("k", 7))).Value.ShouldBe(14);
        (await AsOwner(handler, "uk", "alice", new PayCommand("k", 5))).Value.ShouldBe(10);
        (await AsOwner(handler, "uk", "alice", new PayCommand("k", 9))).Error.Code.ShouldBe("idempotency.key_reuse");

        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_separator_inside_the_tenant_or_caller_cannot_make_two_owners_share_a_scope()
    {
        var store = new RecordingStore();
        var handler = new IdempotentCommandHandler<PayCommand, int>(new CountingPayHandler(), store);

        await AsOwner(handler, "a/b", "c", new PayCommand("k", 1));
        await AsOwner(handler, "a", "b/c", new PayCommand("k", 1));

        store.Scopes.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task A_result_stored_before_keys_were_scoped_still_answers_the_same_request_and_only_that_one()
    {
        var store = new RecordingStore();
        var inner = new CountingPayHandler();
        var handler = new IdempotentCommandHandler<PayCommand, int>(inner, store);
        (await handler.HandleAsync(new PayCommand("old", 5), CancellationToken.None)).Value.ShouldBe(10);
        inner.Calls.ShouldBe(1);

        using var replay = IdempotencyScope.Begin();
        IdempotencyScope.OwnedBy("uk", "alice");
        (await handler.HandleAsync(new PayCommand("old", 5), CancellationToken.None)).Value.ShouldBe(10);
        replay.Replayed.ShouldBeTrue();
        inner.Calls.ShouldBe(1);

        (await AsOwner(handler, "uk", "bob", new PayCommand("old", 6))).Value.ShouldBe(12);
        inner.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_key_in_progress_tells_the_caller_when_to_retry()
    {
        var handler = new IdempotentCommandHandler<PayCommand, int>(new CountingPayHandler(), new InProgressStore(TimeSpan.FromSeconds(12)));
        var unknown = new IdempotentCommandHandler<PayCommand, int>(new CountingPayHandler(), new InProgressStore(null));

        var busy = await handler.HandleAsync(new PayCommand("k", 1), CancellationToken.None);
        var busyUnknown = await unknown.HandleAsync(new PayCommand("k", 1), CancellationToken.None);

        busy.Error.Code.ShouldBe("idempotency.in_progress");
        busy.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(12));
        busyUnknown.Error.RetryAfter.ShouldBe(IdempotentCommandHandler<PayCommand, int>.DefaultRetryAfter);
    }

    private sealed class InProgressStore(TimeSpan? retryAfter) : IIdempotencyStore
    {
        public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct) =>
            Task.FromResult(new IdempotencyBegin(IdempotencyState.InProgress, RetryAfter: retryAfter));

        public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct) => Task.CompletedTask;

        public Task AbortAsync(string scope, string key, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>An in-memory store that also answers the unscoped lookup, as the Mongo store does for documents written before the scoping.</summary>
    private sealed class RecordingStore : IIdempotencyStore
    {
        private readonly InMemoryIdempotencyStore _inner = new();
        private readonly Dictionary<(string, string), (string Hash, string Payload)> _completed = [];
        private readonly Dictionary<(string, string), string> _hashes = [];

        public List<string> Scopes { get; } = [];

        public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct)
        {
            Scopes.Add(scope);
            _hashes[(scope, key)] = requestHash;
            return _inner.BeginAsync(scope, key, requestHash, ct);
        }

        public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct)
        {
            _completed[(scope, key)] = (_hashes[(scope, key)], payload);
            return _inner.CompleteAsync(scope, key, payload, ct);
        }

        public Task AbortAsync(string scope, string key, CancellationToken ct) => _inner.AbortAsync(scope, key, ct);

        public Task<string?> FindUnscopedResultAsync(string scope, string key, string requestHash, CancellationToken ct) =>
            Task.FromResult(_completed.TryGetValue((scope, key), out var stored) && stored.Hash == requestHash ? stored.Payload : null);
    }
}
