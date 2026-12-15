using Lab.Projections;
using Npgsql;

namespace Lab.Postgres;

/// <summary>
/// The fence for a checkpoint table shaped (projection text PRIMARY KEY, position bigint, fence bigint), where a position of -1 means
/// "start from the beginning". Claim runs first inside the writer's transaction: it raises the fence to the current token and locks the
/// row, or returns no row because the fence is already higher, and then the whole transaction is refused. Without a token it does nothing.
/// </summary>
public static class PostgresCheckpointFence
{
    public static string AddColumnSql(string table) => $"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS fence bigint NOT NULL DEFAULT 0;";

    public static async Task ClaimAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string table, string projection, CancellationToken ct)
    {
        if (ProjectionFence.Current is not { } token)
        {
            return;
        }

        await using var claim = new NpgsqlCommand($"""
            INSERT INTO {table} AS c (projection, position, fence) VALUES (@projection, -1, @token)
            ON CONFLICT (projection) DO UPDATE SET fence = EXCLUDED.fence WHERE c.fence <= EXCLUDED.fence
            RETURNING fence
            """, connection, tx);
        claim.Parameters.AddWithValue("projection", projection);
        claim.Parameters.AddWithValue("token", token);
        if (await claim.ExecuteScalarAsync(ct) is null)
        {
            throw new FencedWriteRejectedException(projection, token);
        }
    }
}
