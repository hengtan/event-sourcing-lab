using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Accounts.Application;

/// <summary>
/// Accounts listed in <see cref="Accounts"/> (account id to shard count) are turned hot at startup; none are by default. A credit to a shard
/// retries with <see cref="CreditRetry"/>, because a credit has no rule a newer state could break, so retrying it longer is always safe. It
/// always resolves an append whose outcome is unknown, whatever this policy says, because the shard finds the credit's token after a reload.
/// <see cref="SweepInterval"/> of zero turns the background sweep off; debits still sweep on demand. <see cref="QueuePerShard"/> makes the
/// credits of one process wait their turn on each shard, so only writers in other processes can still collide.
/// </summary>
public sealed record HotAccountOptions(IReadOnlyDictionary<Guid, int> Accounts, ConcurrencyRetry CreditRetry, TimeSpan SweepInterval, bool QueuePerShard = true)
{
    public static HotAccountOptions Default { get; } =
        new(new Dictionary<Guid, int>(), new ConcurrencyRetry(30, TimeSpan.FromMilliseconds(50)), TimeSpan.FromSeconds(5));
}

public static class HotShardRouter
{
    public const string StreamCategory = "accountshard";

    /// <summary>Stable across processes and restarts, unlike string.GetHashCode, so the same token always reaches the same shard.</summary>
    public static int ShardFor(string token, int shards)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % (uint)shards);
    }

    public static string TokenOf(string? reference, string idempotencyKey) => reference is { Length: > 0 } r ? $"ref:{r}" : $"key:{idempotencyKey}";
}

/// <summary>
/// Which accounts are hot, remembered once seen. A hot account never turns cold again and its shard count never changes, so a positive entry
/// never goes stale. It also holds one gate per shard, so the credits one process sends to a shard queue up instead of racing each other.
/// Each entry keeps the derived event ids the primary held when it was seen hot. Once an account is hot every credit goes to a shard, so
/// that set is final: a keyed credit whose first attempt landed on the primary before the account turned hot is found in it without a read.
/// </summary>
public sealed class HotAccountDirectory
{
    private sealed record Entry(int Shards, FrozenSet<Guid> KeyedBeforeHot);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public SemaphoreSlim GateFor(string shardId) => _gates.GetOrAdd(shardId, _ => new SemaphoreSlim(1, 1));

    public int? ShardsOf(Guid accountId) => _entries.TryGetValue(accountId, out var e) ? e.Shards : null;

    public bool HeldBeforeHot(Guid accountId, Guid eventId) => _entries.TryGetValue(accountId, out var e) && e.KeyedBeforeHot.Contains(eventId);

    public void Remember(Account account)
    {
        if (account.IsHot)
        {
            _entries.TryAdd(account.Id, new Entry(account.HotShards, account.KeyedEvents.ToFrozenSet()));
        }
    }
}

public sealed record ShardBalance(int Shard, long Revision, decimal Credited, decimal Swept)
{
    public decimal Pending => Credited - Swept;
}

/// <summary>The balance a hot account reports: the primary balance plus what the shards hold that has not been swept yet.</summary>
public sealed record HotAccountView(Account Primary, IReadOnlyList<ShardBalance> Shards)
{
    public decimal Pending => Shards.Sum(s => s.Pending);

    public decimal Balance => Primary.Balance + Pending;
}

/// <summary>
/// Independent checks over the raw events of one hot account. <see cref="Reported"/> is what the account says it holds;
/// <see cref="FromEvents"/> sums every credit and debit straight from the streams, ignoring sweeps, which only move money inside the account.
/// </summary>
public sealed record HotReconciliation(
    Guid AccountId, decimal Primary, decimal Pending, decimal Reported, decimal FromEvents, decimal LowestPrimary, IReadOnlyList<string> Problems)
{
    public bool Healthy => Problems.Count == 0;
}

public sealed class HotAccounts(
    AggregateExecutor<Account, Guid> accounts,
    AggregateExecutor<AccountShard, string> shards,
    IAggregateRepository<Account, Guid> accountRepository,
    IAggregateRepository<AccountShard, string> shardRepository,
    IEventStore store,
    HotAccountDirectory directory,
    HotAccountOptions options,
    TimeProvider time,
    UnknownOutcomeBudget? unknownOutcome = null)
{
    private readonly UnknownOutcomeBudget _unknownOutcome = unknownOutcome ?? UnknownOutcomeBudget.Default;

    public async Task<Result> EnableAsync(Guid accountId, int shardCount, CancellationToken ct)
    {
        var enabled = await accounts.ExecuteAsync(accountId, a => a.EnableHot(shardCount, time.GetUtcNow()), EventMetadata.Empty, ct,
            [("command", "enable-hot"), ("hot.shards", shardCount)], ConcurrencyRetry.Default.Resolving(_unknownOutcome));
        if (enabled.IsFailure)
        {
            return enabled;
        }

        var account = await accountRepository.LoadAsync(accountId, ct);
        if (account is null)
        {
            return Error.NotFound("aggregate.not_found", $"Account '{accountId}' was not found.");
        }

        for (var k = 0; k < account.HotShards; k++)
        {
            await EnsureShardAsync(account, k, ct);
        }

        directory.Remember(account);
        return Result.Success();
    }

    private async Task EnsureShardAsync(Account account, int shard, CancellationToken ct)
    {
        if (await shardRepository.LoadAsync(AccountShard.IdOf(account.Id, shard), ct) is not null)
        {
            return;
        }

        await shards.CreateAsync(AccountShard.Open(account.Id, shard, account.Currency, account.TenantId, time.GetUtcNow()), EventMetadata.Empty, ct);
    }

    public async Task<bool> PrimaryHoldsReferenceAsync(Guid accountId, string reference, CancellationToken ct) =>
        (await accountRepository.LoadAsync(accountId, ct))?.HasReference(reference) == true;

    public async Task<Result> CreditAsync(Guid accountId, int shardCount, decimal amount, string token, string? reference, Guid? counterparty, EventMetadata metadata, CancellationToken ct)
    {
        var shard = HotShardRouter.ShardFor(token, shardCount);
        var id = AccountShard.IdOf(accountId, shard);
        var tags = new (string, object?)[] { ("command", "deposit"), ("hot.shard", shard), ("command.amount", (double)amount) };
        var gate = options.QueuePerShard ? directory.GateFor(id) : null;
        var retry = options.CreditRetry.Resolving(_unknownOutcome);
        if (gate is not null)
        {
            await gate.WaitAsync(ct);
        }

        try
        {
            var result = await shards.ExecuteAsync(id, s => s.Credit(amount, token, reference, counterparty, time.GetUtcNow()), metadata, ct, tags, retry);
            if (result.IsFailure && result.Error.Type == ErrorType.NotFound && await accountRepository.LoadAsync(accountId, ct) is { IsHot: true } account)
            {
                await EnsureShardAsync(account, shard, ct);
                result = await shards.ExecuteAsync(id, s => s.Credit(amount, token, reference, counterparty, time.GetUtcNow()), metadata, ct, tags, retry);
            }

            return result;
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <summary>
    /// Reads the primary first and the shards after it. A shard only grows, so what it holds now covers everything the primary already swept
    /// from it. Each shard costs one read: its newest event carries the running total.
    /// </summary>
    public async Task<HotAccountView?> ViewAsync(Account primary, CancellationToken ct)
    {
        if (!primary.IsHot)
        {
            return null;
        }

        var newest = await Task.WhenAll(Enumerable.Range(0, primary.HotShards)
            .Select(k => store.ReadLastAsync(StreamId.For(HotShardRouter.StreamCategory, AccountShard.IdOf(primary.Id, k)), ct)));
        var balances = newest.Select((e, k) => new ShardBalance(
            k, e?.Revision ?? -1, e?.Data is AccountShardCredited c ? c.Total.ToMajor() : 0m, primary.SweptTotal[k])).ToList();
        return new HotAccountView(primary, balances);
    }

    /// <summary>
    /// One append on the primary stream moves every shard's new money at once, so a sweep either happens whole or not at all. An append whose
    /// outcome is unknown is decided again: the watermark of each shard makes the second decision move nothing the first one moved. The
    /// amount returned is only what this call knows it moved, so it is 0 when the money moved under an answer that was lost.
    /// </summary>
    public async Task<Result<decimal>> SweepAsync(Guid accountId, CancellationToken ct)
    {
        var swept = await SweepPendingAsync(accountId, ct);
        return swept.IsSuccess ? swept.Value.Moved : swept.Error;
    }

    private async Task<Result<(decimal Moved, bool HadPending)>> SweepPendingAsync(Guid accountId, CancellationToken ct)
    {
        var primary = await accountRepository.LoadAsync(accountId, ct);
        if (primary is null)
        {
            return Error.NotFound("aggregate.not_found", $"Account '{accountId}' was not found.");
        }

        var view = await ViewAsync(primary, ct);
        if (view is null)
        {
            return (0m, false);
        }

        directory.Remember(primary);
        var positions = view.Shards.Where(s => s.Revision >= 0).Select(s => new ShardPosition(s.Shard, s.Revision, s.Credited)).ToList();
        if (positions.Count == 0 || view.Pending == 0m)
        {
            return (0m, false);
        }

        var moved = 0m;
        var swept = await accounts.ExecuteAsync(accountId, a =>
        {
            var outcome = a.SweepShards(positions, time.GetUtcNow());
            moved = outcome.IsSuccess ? outcome.Value : 0m;
            return outcome;
        }, EventMetadata.Empty, ct, [("command", "sweep")], ConcurrencyRetry.Default.Resolving(_unknownOutcome));

        if (swept.IsFailure)
        {
            return swept.Error;
        }

        if (moved > 0m)
        {
            LabMetrics.HotAccountSwept(primary.HotShards);
        }

        return (moved, true);
    }

    /// <summary>
    /// A debit only spends the primary balance. When that is short and the account is hot, the shards are swept once and the debit is tried
    /// again whenever the sweep found money pending and succeeded, whatever amount it reports, because a sweep settled after a lost answer
    /// reports 0 although the money is on the primary. The second debit reloads the primary, so it spends only what is really there.
    /// </summary>
    public static async Task<Result> DebitAsync(HotAccounts? hot, Guid accountId, Func<Task<Result>> debit, CancellationToken ct)
    {
        var result = await debit();
        if (hot is null || result.IsSuccess || result.Error.Code != AccountErrors.InsufficientFunds.Code)
        {
            return result;
        }

        var swept = await hot.SweepPendingAsync(accountId, ct);
        return swept.IsSuccess && swept.Value.HadPending ? await debit() : result;
    }

    public async Task<HotReconciliation?> ReconcileAsync(Guid accountId, CancellationToken ct)
    {
        var primaryStream = await store.ReadStreamAsync(StreamId.For(ServiceCollectionExtensions.StreamCategory, accountId), 0, ct);
        if (primaryStream.Count == 0)
        {
            return null;
        }

        var primary = Account.FromHistory(primaryStream.Select(e => e.Data));
        if (!primary.IsHot)
        {
            return null;
        }

        var problems = new List<string>();
        var running = 0m;
        var lowest = 0m;
        var external = 0m;
        var sweptByShard = new decimal[primary.HotShards];
        foreach (var e in primaryStream.Select(e => e.Data))
        {
            var (delta, isSweep) = e switch
            {
                MoneyDeposited d => (d.Amount.ToMajor(), false),
                MoneyWithdrawn w => (-w.Amount.ToMajor(), false),
                MoneyTransferred t => (-t.Amount.ToMajor(), false),
                CardPurchaseAuthorized c => (-c.Amount.ToMajor(), false),
                ShardSwept s => (s.Amount.ToMajor(), true),
                _ => (0m, false),
            };

            running += delta;
            lowest = Math.Min(lowest, running);
            if (isSweep)
            {
                var sweep = (ShardSwept)e;
                sweptByShard[sweep.Shard] += sweep.Amount.ToMajor();
            }
            else
            {
                external += delta;
            }
        }

        if (lowest < 0m)
        {
            problems.Add($"primary_went_negative:{lowest}");
        }

        if (running != primary.Balance)
        {
            problems.Add("primary_fold_mismatch");
        }

        var pending = 0m;
        for (var k = 0; k < primary.HotShards; k++)
        {
            var events = await store.ReadStreamAsync(StreamId.For(HotShardRouter.StreamCategory, AccountShard.IdOf(accountId, k)), 0, ct);
            var credited = 0m;
            foreach (var credit in events.Select(e => e.Data).OfType<AccountShardCredited>())
            {
                credited += credit.Amount.ToMajor();
                if (credit.Total.ToMajor() != credited)
                {
                    problems.Add($"shard_{k}_running_total_is_wrong");
                    break;
                }
            }

            if (sweptByShard[k] != primary.SweptTotal[k])
            {
                problems.Add($"shard_{k}_sweeps_do_not_add_up");
            }

            if (primary.SweptTotal[k] > credited)
            {
                problems.Add($"shard_{k}_swept_more_than_it_received");
            }

            external += credited;
            pending += credited - primary.SweptTotal[k];
        }

        var reported = primary.Balance + pending;
        if (reported != external)
        {
            problems.Add("reported_balance_differs_from_events");
        }

        return new HotReconciliation(accountId, primary.Balance, pending, reported, external, lowest, problems);
    }
}

public sealed record ShardTotal(string Id, Guid AccountId, int Shard, decimal Credited, long Version);

public sealed class HotShardProjection(IReadModelStore<ShardTotal> store) : IProjection
{
    public const string ProjectionName = "accounts-hot-shards";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        var id = e.Stream.Value[(HotShardRouter.StreamCategory.Length + 1)..];
        return e.Data switch
        {
            AccountShardOpened o => store.ApplyAsync(Name, e.Position, id, _ => new ShardTotal(id, o.AccountId, o.Shard, 0m, e.Revision), ct),
            AccountShardCredited c => store.ApplyAsync(Name, e.Position, id,
                current => (current ?? throw new InvalidOperationException($"Credit arrived before the shard was opened on {e.Stream}."))
                    with { Credited = current.Credited + c.Amount.ToMajor(), Version = e.Revision }, ct),
            _ => store.CheckpointAsync(Name, e.Position, ct),
        };
    }

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}

/// <summary>Turns on the accounts listed in configuration, then sweeps every hot account on an interval so the primary balance does not fall far behind.</summary>
/// <summary>
/// With leader election on, only the replica that holds the sweeper lease runs the periodic sweep. Enabling the configured accounts still
/// runs on every replica, because it is idempotent and guarded by the stream's expected revision.
/// </summary>
public sealed class HotAccountSweeper(
    IServiceScopeFactory scopes, HotAccountOptions options, ILogger<HotAccountSweeper> logger, LeaderElection? election = null) : BackgroundService
{
    public const string Role = "hot-account-sweeper";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var (accountId, shardCount) in options.Accounts)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var enabled = await scope.ServiceProvider.GetRequiredService<HotAccounts>().EnableAsync(accountId, shardCount, stoppingToken);
                if (enabled.IsFailure)
                {
                    logger.LogWarning("Hot account {AccountId} was not enabled: {Code}.", accountId, enabled.Error.Code);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Enabling hot account {AccountId} failed.", accountId);
            }
        }

        if (options.SweepInterval <= TimeSpan.Zero)
        {
            return;
        }

        await (election ?? LeaderElection.Off).RunAsLeaderAsync(Role, (_, ct) => SweepWhileLeadingAsync(ct), stoppingToken);
    }

    private async Task SweepWhileLeadingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await SweepAllAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async Task SweepAllAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var shardTotals = scope.ServiceProvider.GetRequiredService<IReadModelStore<ShardTotal>>();
        var hot = scope.ServiceProvider.GetRequiredService<HotAccounts>();
        foreach (var accountId in (await shardTotals.ListAsync(string.Empty, ct)).Select(s => s.AccountId).Distinct())
        {
            try
            {
                await hot.SweepAsync(accountId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Sweeping hot account {AccountId} failed; the next tick tries again.", accountId);
            }
        }
    }
}
