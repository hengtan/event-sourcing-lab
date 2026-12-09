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

public sealed record IdempotencyBegin(IdempotencyState State, string? Payload = null);

public interface IIdempotencyStore
{
    Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct);

    Task CompleteAsync(string scope, string key, string payload, CancellationToken ct);

    Task AbortAsync(string scope, string key, CancellationToken ct);
}
