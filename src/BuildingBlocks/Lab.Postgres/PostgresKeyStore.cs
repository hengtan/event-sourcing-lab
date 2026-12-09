using System.Security.Cryptography;
using Lab.Privacy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Postgres;

public sealed record PersonalDataOptions(string ConnectionString, string Database, string MasterKeyBase64)
{
    /// <summary>Fails closed: without a valid 256-bit master key the service refuses to start instead of storing keys in the clear.</summary>
    public byte[] MasterKey()
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(MasterKeyBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            key = [];
        }

        return key.Length == AesGcmBox.KeySize
            ? key
            : throw new InvalidOperationException("Privacy:MasterKey must be 32 random bytes in base64. Generate one with: openssl rand -base64 32");
    }
}

/// <summary>
/// Keys live in their own database and are stored wrapped by the master key, like a small KMS. The wrapped key is bound to
/// the subject id, so a row copied under another subject id cannot be opened.
/// </summary>
public sealed class PostgresKeyStore(PersonalDataOptions options) : IKeyStore, IAsyncDisposable
{
    private const string Ddl = """
        SELECT pg_advisory_xact_lock(727001);
        CREATE TABLE IF NOT EXISTS subject_keys (
            subject_id uuid PRIMARY KEY, wrapped_key bytea NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
        """;

    private readonly byte[] _master = options.MasterKey();
    private readonly SemaphoreSlim _init = new(1, 1);
    private NpgsqlDataSource? _source;

    public async Task<byte[]> GetOrCreateAsync(Guid subject, CancellationToken ct)
    {
        var source = await SourceAsync(ct);
        var fresh = AesGcmBox.NewKey();
        await using (var insert = source.CreateCommand(
            "INSERT INTO subject_keys (subject_id, wrapped_key) VALUES (@id, @key) ON CONFLICT (subject_id) DO NOTHING"))
        {
            insert.Parameters.AddWithValue("id", subject);
            insert.Parameters.AddWithValue("key", AesGcmBox.Seal(_master, fresh, subject.ToByteArray()));
            await insert.ExecuteNonQueryAsync(ct);
        }

        return await FindAsync(subject, ct) ?? throw new InvalidOperationException("The subject key vanished right after creation.");
    }

    public async Task<byte[]?> FindAsync(Guid subject, CancellationToken ct)
    {
        var source = await SourceAsync(ct);
        await using var select = source.CreateCommand("SELECT wrapped_key FROM subject_keys WHERE subject_id = @id");
        select.Parameters.AddWithValue("id", subject);
        return await select.ExecuteScalarAsync(ct) is byte[] wrapped ? AesGcmBox.Open(_master, wrapped, subject.ToByteArray()) : null;
    }

    public async Task<bool> DeleteAsync(Guid subject, CancellationToken ct)
    {
        var source = await SourceAsync(ct);
        await using var delete = source.CreateCommand("DELETE FROM subject_keys WHERE subject_id = @id");
        delete.Parameters.AddWithValue("id", subject);
        return await delete.ExecuteNonQueryAsync(ct) == 1;
    }

    public async ValueTask DisposeAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync();
        }

        _init.Dispose();
    }

    private async Task<NpgsqlDataSource> SourceAsync(CancellationToken ct)
    {
        if (_source is not null)
        {
            return _source;
        }

        await _init.WaitAsync(ct);
        try
        {
            if (_source is null)
            {
                await PostgresDatabase.EnsureExistsAsync(options.ConnectionString, options.Database, ct);
                var source = NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(options.ConnectionString, options.Database));
                await using var command = source.CreateCommand(Ddl);
                await command.ExecuteNonQueryAsync(ct);
                _source = source;
            }

            return _source;
        }
        finally
        {
            _init.Release();
        }
    }
}

public static class PersonalDataServiceCollectionExtensions
{
    public static IServiceCollection AddPersonalDataProtection(this IServiceCollection services, PersonalDataOptions options)
    {
        _ = options.MasterKey();
        return services
            .AddSingleton<IKeyStore>(_ => new PostgresKeyStore(options))
            .AddSingleton<IPersonalDataProtector, PersonalDataProtector>();
    }
}
