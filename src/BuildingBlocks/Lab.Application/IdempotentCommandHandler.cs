using System.Security.Cryptography;
using System.Text.Json;
using Lab.SharedKernel;

namespace Lab.Application;

/// <summary>
/// Keys are scoped by command and, inside a request, by the tenant and the caller (<see cref="IdempotencyScope.Owner"/>), so two tenants or
/// two customers that pick the same key neither replay nor block each other's writes. A key stored before that scoping still answers the
/// request it was stored for. See docs/GATEWAY.md.
/// </summary>
public sealed class IdempotentCommandHandler<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    IIdempotencyStore store) : ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>, IIdempotentCommand
{
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(1);

    private static readonly string CommandScope = typeof(TCommand).FullName!;

    public async Task<Result<TResult>> HandleAsync(TCommand command, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
        var owner = IdempotencyScope.CurrentOwner;
        var scope = owner is null ? CommandScope : $"{CommandScope}/{owner}";
        var begin = await store.BeginAsync(scope, command.IdempotencyKey, hash, ct);

        switch (begin.State)
        {
            case IdempotencyState.Completed:
                return Replay(begin.Payload!);
            case IdempotencyState.PayloadMismatch:
                LabMetrics.IdempotencyHit(typeof(TCommand).Name, "payload_mismatch");
                return Error.BusinessRule("idempotency.key_reuse", "This Idempotency-Key was already used with a different request.");
            case IdempotencyState.InProgress:
                LabMetrics.IdempotencyHit(typeof(TCommand).Name, "in_progress");
                return Error.Conflict(
                    "idempotency.in_progress",
                    "A request with this Idempotency-Key is still being processed. Repeat it with the same key after the time in Retry-After.")
                    with { RetryAfter = begin.RetryAfter ?? DefaultRetryAfter };
        }

        try
        {
            if (owner is not null && await store.FindUnscopedResultAsync(CommandScope, command.IdempotencyKey, hash, ct) is { } stored)
            {
                await store.CompleteAsync(scope, command.IdempotencyKey, stored, ct);
                return Replay(stored);
            }

            var result = await inner.HandleAsync(command, ct);
            if (result.IsSuccess)
            {
                await store.CompleteAsync(scope, command.IdempotencyKey, JsonSerializer.Serialize(result.Value), ct);
            }
            else
            {
                await store.AbortAsync(scope, command.IdempotencyKey, ct);
            }

            return result;
        }
        catch
        {
            await store.AbortAsync(scope, command.IdempotencyKey, CancellationToken.None);
            throw;
        }
    }

    private static Result<TResult> Replay(string payload)
    {
        LabMetrics.IdempotencyHit(typeof(TCommand).Name, "replayed");
        IdempotencyScope.MarkReplayed();
        return JsonSerializer.Deserialize<TResult>(payload)!;
    }
}
