using Lab.SharedKernel;

namespace Lab.Application;

public interface ICommand<TResult>;

public interface ICommandHandler<in TCommand, TResult> where TCommand : ICommand<TResult>
{
    Task<Result<TResult>> HandleAsync(TCommand command, CancellationToken ct);
}

public interface IIdempotentCommand
{
    string IdempotencyKey { get; }
}

public enum IdempotencyState { Started, InProgress, Completed, PayloadMismatch }

/// <summary><paramref name="RetryAfter"/> is set on <see cref="IdempotencyState.InProgress"/> when the store knows how long the reservation still holds.</summary>
public sealed record IdempotencyBegin(IdempotencyState State, string? Payload = null, TimeSpan? RetryAfter = null);

public interface IIdempotencyStore
{
    Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct);

    /// <summary>
    /// The result stored under <paramref name="scope"/> and <paramref name="key"/> before keys were scoped by tenant and caller, only when it
    /// answered exactly this request (the same hash). A store that never held unscoped keys has none.
    /// </summary>
    Task<string?> FindUnscopedResultAsync(string scope, string key, string requestHash, CancellationToken ct) => Task.FromResult<string?>(null);

    Task CompleteAsync(string scope, string key, string payload, CancellationToken ct);

    Task AbortAsync(string scope, string key, CancellationToken ct);
}
