using Npgsql;

namespace Lab.Postgres;

/// <summary>The transaction the outbox joins. Set only while a unit of work runs, so an outbox write outside one fails.</summary>
public static class PostgresTransactionContext
{
    private static readonly AsyncLocal<NpgsqlTransaction?> Ambient = new();

    public static NpgsqlTransaction? Current => Ambient.Value;

    internal static void Set(NpgsqlTransaction? transaction) => Ambient.Value = transaction;
}

public interface IPostgresUnitOfWork
{
    /// <summary>Runs the work and the outbox writes it makes in one ACID transaction. Any exception rolls all of it back.</summary>
    Task<T> ExecuteAsync<T>(Func<NpgsqlTransaction, CancellationToken, Task<T>> work, CancellationToken ct);
}

public sealed class PostgresUnitOfWork(NpgsqlDataSource dataSource) : IPostgresUnitOfWork, Lab.Messaging.IUnitOfWork
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
        ExecuteAsync((_, token) => work(token), ct);

    public async Task<T> ExecuteAsync<T>(Func<NpgsqlTransaction, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        PostgresTransactionContext.Set(transaction);
        try
        {
            var result = await work(transaction, ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        finally
        {
            PostgresTransactionContext.Set(null);
        }
    }
}

public static class UnitOfWorkExtensions
{
    public static Task ExecuteAsync(
        this IPostgresUnitOfWork unitOfWork, Func<NpgsqlTransaction, CancellationToken, Task> work, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(async (tx, token) =>
        {
            await work(tx, token);
            return true;
        }, ct);
}
