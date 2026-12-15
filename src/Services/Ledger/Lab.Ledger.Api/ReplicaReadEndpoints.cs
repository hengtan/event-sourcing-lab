using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.Web;
using Npgsql;

namespace Lab.Ledger.Api;

public static partial class LedgerEndpoints
{
    public const string CommitPositionHeader = "X-Commit-Position";
    public const string MinPositionHeader = "X-Min-Position";
    public const string ReadSourceHeader = "X-Read-Source";
    public const string ReadReasonHeader = "X-Read-Reason";

    /// <summary>
    /// With a replica configured, a successful write answers with the primary's WAL position taken after the commit. Failing to read the
    /// position never fails the write, which already committed: the header is simply absent and the client reads without a token.
    /// </summary>
    private static async Task StampCommitPositionAsync(HttpContext http, object? result)
    {
        if (result is not IStatusCodeHttpResult { StatusCode: >= 200 and < 300 } || http.RequestServices.GetService<IWalPositions>() is not { } positions)
        {
            return;
        }

        try
        {
            http.Response.Headers[CommitPositionHeader] = (await positions.PrimaryAsync(http.RequestAborted)).ToString();
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            http.Response.Headers.Remove(CommitPositionHeader);
        }
    }

    /// <summary>
    /// Without a replica the read runs on the primary as before. With one, X-Min-Position decides: absent, the replica answers and may be
    /// behind; present, the replica answers only once it replayed that far, and otherwise the primary does. X-Read-Source and X-Read-Reason say which.
    /// </summary>
    private static async Task<IResult> RoutedReadAsync<T>(HttpContext http, Func<IJournalStore, CancellationToken, Task<T>> read, Func<Task<T>> primaryOnly, CancellationToken ct)
    {
        if (http.RequestServices.GetService<ReplicaRoutedReads>() is not { } reads)
        {
            return Results.Ok(await primaryOnly());
        }

        var values = http.Request.Headers[MinPositionHeader];
        WalPosition? atLeast = null;
        if (values.Count > 0)
        {
            if (values.Count != 1 || !WalPosition.TryParse(values[0], out var parsed))
            {
                return Error.Validation("read.invalid_min_position", $"{MinPositionHeader} must be a single WAL position such as 0/16B3748, as {CommitPositionHeader} returned it.").ToProblem();
            }

            atLeast = parsed;
        }

        var routed = await reads.ReadAsync(atLeast, read, ct);
        ReplicaMetrics.Routed(routed.Route);
        http.Response.Headers[ReadSourceHeader] = routed.Route.Source == ReadSource.Replica ? "replica" : "primary";
        http.Response.Headers[ReadReasonHeader] = routed.Route.Reason;
        return Results.Ok(routed.Value);
    }
}
