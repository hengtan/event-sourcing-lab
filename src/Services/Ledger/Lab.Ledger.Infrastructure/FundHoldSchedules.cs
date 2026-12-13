using Lab.Ledger.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>The schedule of a single process, for tests and the in-memory mode. It does not survive a restart; the Postgres one does.</summary>
public sealed class InMemoryFundHoldSchedule : IFundHoldSchedule
{
    private sealed record Row(FundHoldDue Due, DateTimeOffset? LeaseUntil, string? Outcome);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Row> _rows = [];

    public Task ScheduleAsync(FundHoldDue due, CancellationToken ct)
    {
        lock (_gate)
        {
            _rows.TryAdd(due.HoldId, new Row(due, null, null));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FundHoldDue>> ClaimDueAsync(DateTimeOffset now, int max, TimeSpan lease, CancellationToken ct)
    {
        lock (_gate)
        {
            var claimed = _rows.Values
                .Where(r => r.Outcome is null && r.Due.DueAt <= now && (r.LeaseUntil is null || r.LeaseUntil <= now))
                .OrderBy(r => r.Due.DueAt)
                .Take(max)
                .Select(r => r.Due)
                .ToList();
            foreach (var due in claimed)
            {
                _rows[due.HoldId] = _rows[due.HoldId] with { LeaseUntil = now + lease };
            }

            return Task.FromResult<IReadOnlyList<FundHoldDue>>(claimed);
        }
    }

    public Task CloseAsync(Guid holdId, string outcome, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(holdId, out var row) && row.Outcome is null)
            {
                _rows[holdId] = row with { Outcome = outcome };
            }
        }

        return Task.CompletedTask;
    }

    public Task ReopenAsync(Guid holdId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(holdId, out var row) && row.Outcome == FundHoldOutcomes.NeverPlaced)
            {
                _rows[holdId] = row with { Outcome = null, LeaseUntil = null };
            }
        }

        return Task.CompletedTask;
    }

    public string? OutcomeOf(Guid holdId)
    {
        lock (_gate)
        {
            return _rows.TryGetValue(holdId, out var row) ? row.Outcome : null;
        }
    }
}

/// <summary>
/// The schedule in Postgres, next to the book. Claiming is one statement: it skips rows another replica holds locked and leases what it takes,
/// so replicas share the work without a coordinator. The lease only spreads work; exactly one close per hold is enforced by the book.
/// </summary>
public sealed class PostgresFundHoldSchedule(NpgsqlDataSource dataSource) : IFundHoldSchedule
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_fund_hold_due (
            hold_id uuid PRIMARY KEY,
            tenant_id text NOT NULL,
            customer_id uuid NOT NULL,
            currency char(3) NOT NULL,
            amount bigint NOT NULL CHECK (amount > 0),
            merchant text NOT NULL,
            placed_at timestamptz NOT NULL,
            due_at timestamptz NOT NULL,
            lease_until timestamptz,
            attempts int NOT NULL DEFAULT 0,
            outcome text,
            closed_at timestamptz);
        CREATE INDEX IF NOT EXISTS ix_ledger_fund_hold_due_open ON ledger_fund_hold_due (due_at) WHERE outcome IS NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task ScheduleAsync(FundHoldDue due, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO ledger_fund_hold_due (hold_id, tenant_id, customer_id, currency, amount, merchant, placed_at, due_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT (hold_id) DO NOTHING
            """);
        command.Parameters.AddWithValue(due.HoldId);
        command.Parameters.AddWithValue(due.TenantId);
        command.Parameters.AddWithValue(due.CustomerId);
        command.Parameters.AddWithValue(due.Currency);
        command.Parameters.AddWithValue(due.Amount);
        command.Parameters.AddWithValue(due.Merchant);
        command.Parameters.AddWithValue(due.PlacedAt);
        command.Parameters.AddWithValue(due.DueAt);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<FundHoldDue>> ClaimDueAsync(DateTimeOffset now, int max, TimeSpan lease, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE ledger_fund_hold_due d SET lease_until = $1 + $3, attempts = d.attempts + 1
            WHERE d.hold_id IN (
                SELECT hold_id FROM ledger_fund_hold_due
                WHERE outcome IS NULL AND due_at <= $1 AND (lease_until IS NULL OR lease_until <= $1)
                ORDER BY due_at LIMIT $2 FOR UPDATE SKIP LOCKED)
            RETURNING d.hold_id, d.tenant_id, d.customer_id, d.currency, d.amount, d.merchant, d.placed_at, d.due_at
            """);
        command.Parameters.AddWithValue(now);
        command.Parameters.AddWithValue(max);
        command.Parameters.AddWithValue(lease);
        var claimed = new List<FundHoldDue>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            claimed.Add(new FundHoldDue(
                reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return claimed;
    }

    public async Task CloseAsync(Guid holdId, string outcome, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("UPDATE ledger_fund_hold_due SET outcome = $2, closed_at = $3 WHERE hold_id = $1 AND outcome IS NULL");
        command.Parameters.AddWithValue(holdId);
        command.Parameters.AddWithValue(outcome);
        command.Parameters.AddWithValue(now);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task ReopenAsync(Guid holdId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE ledger_fund_hold_due SET outcome = NULL, closed_at = NULL, lease_until = NULL WHERE hold_id = $1 AND outcome = $2");
        command.Parameters.AddWithValue(holdId);
        command.Parameters.AddWithValue(FundHoldOutcomes.NeverPlaced);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> OutcomeOfAsync(Guid holdId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT outcome FROM ledger_fund_hold_due WHERE hold_id = $1");
        command.Parameters.AddWithValue(holdId);
        return await command.ExecuteScalarAsync(ct) as string;
    }
}

/// <summary>
/// Polls the durable schedule. Holds:ExpiryPollSeconds sets the pause between passes (5 by default); Holds:ExpiryWorker = false turns the worker
/// off in a process, for example a replica that only serves reads. A failed pass is logged and the next one tries again.
/// </summary>
public sealed partial class FundHoldExpiryWorker(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<FundHoldExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.Equals(configuration["Holds:ExpiryWorker"], "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var pause = TimeSpan.FromSeconds(int.TryParse(configuration["Holds:ExpiryPollSeconds"], out var seconds) && seconds > 0 ? seconds : 5);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(ex);
            }

            try
            {
                await Task.Delay(pause, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A fund hold expiry pass failed; the next pass will try again.")]
    private partial void LogPassFailed(Exception ex);
}
