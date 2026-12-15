using System.Data;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// Runs a unit of work as a SERIALIZABLE transaction and starts it again from scratch when Postgres aborts it with 40001
/// (serialization_failure) or 40P01 (deadlock_detected). Serializable only stays correct if the caller retries the whole transaction,
/// reads included, because the abort is how Postgres refuses an outcome no serial order could produce.
/// </summary>
public static class SerializableRetry
{
    public sealed record Outcome<T>(T Value, int Attempts);

    public static bool IsRetryable(PostgresException exception) =>
        exception.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected;

    public static async Task<Outcome<T>> RunAsync<T>(NpgsqlDataSource data, Func<Tx, Task<T>> work, int maxAttempts = 50)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var tx = await Tx.BeginAsync(data, IsolationLevel.Serializable);
            try
            {
                var value = await work(tx);
                await tx.CommitAsync();
                return new Outcome<T>(value, attempt);
            }
            catch (PostgresException e) when (IsRetryable(e) && attempt < maxAttempts)
            {
                await Task.Delay(Random.Shared.Next(1, 5 * attempt));
            }
        }
    }
}
