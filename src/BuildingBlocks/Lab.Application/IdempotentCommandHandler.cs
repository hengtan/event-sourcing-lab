using System.Text.Json;
using Lab.SharedKernel;

namespace Lab.Application;

public sealed class IdempotentCommandHandler<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    IIdempotencyStore store) : ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>, IIdempotentCommand
{
    private static readonly string Scope = typeof(TCommand).FullName!;

    public async Task<Result<TResult>> HandleAsync(TCommand command, CancellationToken ct)
    {
        var begin = await store.BeginAsync(Scope, command.IdempotencyKey, ct);

        switch (begin.State)
        {
            case IdempotencyState.Completed:
                return JsonSerializer.Deserialize<TResult>(begin.Payload!)!;
            case IdempotencyState.InProgress:
                return Error.Conflict("idempotency.in_progress", "A request with this Idempotency-Key is still being processed.");
        }

        try
        {
            var result = await inner.HandleAsync(command, ct);
            if (result.IsSuccess)
            {
                await store.CompleteAsync(Scope, command.IdempotencyKey, JsonSerializer.Serialize(result.Value), ct);
            }
            else
            {
                await store.AbortAsync(Scope, command.IdempotencyKey, ct);
            }

            return result;
        }
        catch
        {
            await store.AbortAsync(Scope, command.IdempotencyKey, CancellationToken.None);
            throw;
        }
    }
}
