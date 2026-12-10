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
}
