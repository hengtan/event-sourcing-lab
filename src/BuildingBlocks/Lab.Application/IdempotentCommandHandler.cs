using System.Security.Cryptography;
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
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
        var begin = await store.BeginAsync(Scope, command.IdempotencyKey, hash, ct);

        switch (begin.State)
        {
            case IdempotencyState.Completed:
                LabMetrics.IdempotencyHit(typeof(TCommand).Name, "replayed");
                IdempotencyScope.MarkReplayed();
                return JsonSerializer.Deserialize<TResult>(begin.Payload!)!;
            case IdempotencyState.PayloadMismatch:
                LabMetrics.IdempotencyHit(typeof(TCommand).Name, "payload_mismatch");
                return Error.BusinessRule("idempotency.key_reuse", "This Idempotency-Key was already used with a different request.");
            case IdempotencyState.InProgress:
                LabMetrics.IdempotencyHit(typeof(TCommand).Name, "in_progress");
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
