using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Ledger.Tests.Model;

public enum BookKind
{
    Memory,
    Postgres,
}

/// <summary>
/// Holds every racer's first write to the book until each racer has either reached its own first write or finished without one. Both have
/// then read the state they decide on before either writes, which is the interleaving a check-then-act bug needs, and it happens on every
/// run instead of once in a few hundred, so a failing sequence fails again when the shrinker or a seed replays it.
/// </summary>
public sealed class RaceBarrier(int racers)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly AsyncLocal<(RaceBarrier Barrier, int Racer)?> Current = new();

    private readonly HashSet<int> _ready = [];
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<T> RunAsync<T>(int racer, Func<Task<T>> work)
    {
        Current.Value = (this, racer);
        try
        {
            return await work();
        }
        finally
        {
            Ready(racer);
        }
    }

    public async Task ArriveAsync()
    {
        if (Current.Value is not ({ } barrier, var racer) || barrier != this || !Ready(racer))
        {
            return;
        }

        try
        {
            await _open.Task.WaitAsync(Timeout);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"A racer waited {Timeout.TotalSeconds} s at the book for the other racer, which never wrote nor finished.", e);
        }
    }

    private bool Ready(int racer)
    {
        lock (_ready)
        {
            if (!_ready.Add(racer))
            {
                return false;
            }

            if (_ready.Count == racers)
            {
                _open.TrySetResult();
            }

            return true;
        }
    }
}

/// <summary>What the test sees of the book across every process of a run: the journals each tenant got, and any reference posted twice.</summary>
public sealed class BookObserver
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _posted = new(StringComparer.Ordinal);
    private readonly HashSet<(string Tenant, string Reference)> _references = [];
    private readonly List<string> _twice = [];

    public RaceBarrier? Race { get; set; }

    public int Posted(string tenant)
    {
        lock (_gate)
        {
            return _posted.GetValueOrDefault(tenant);
        }
    }

    public IReadOnlyList<string> PostedTwice()
    {
        lock (_gate)
        {
            return [.. _twice];
        }
    }

    public void Record(Journal journal)
    {
        lock (_gate)
        {
            _posted[journal.TenantId] = _posted.GetValueOrDefault(journal.TenantId) + 1;
            if (!_references.Add((journal.TenantId, journal.Reference)))
            {
                _twice.Add($"{journal.TenantId} {journal.Reference}");
            }
        }
    }
}

/// <summary>The book a process writes to, as the test sees it: every journal the store accepts is recorded, and during a race the first write of each racer waits at the barrier.</summary>
public sealed class ObservedBook(IJournalStore inner, BookObserver observer) : IJournalStore
{
    public async Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        if (observer.Race is { } race)
        {
            await race.ArriveAsync();
        }

        var posted = await inner.PostAsync(journal, ct);
        if (posted is { IsSuccess: true, Value: PostOutcome.Posted })
        {
            observer.Record(journal);
        }

        return posted;
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
}

/// <summary>What the Ledger answered to a step, with the id it returned for a step that creates something, and the error code when it refused.</summary>
public sealed record Observed(bool Ok, int Expired, Guid? Created, string Detail)
{
    public Outcome Outcome => new(Ok, Expired);
}

/// <summary>
/// One run against a real book: the durable parts every process shares (the book, the event store, the hold schedule, the bank and the
/// clock) and the process serving commands now, which a restart replaces with a new one whose idempotency cache is empty. In Postgres
/// each run gets its own schema, so runs in parallel never see each other's journals or due holds, and the schema is dropped at the end.
/// </summary>
public sealed class LedgerWorld : IAsyncDisposable
{
    public const string PostgresVariable = "LAB_MODEL_POSTGRES";

    public const string DefaultPostgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";

    private readonly Func<IJournalStore> _openBook;
    private readonly Func<IJournalStore, IJournalStore> _fault;
    private readonly InMemoryEventStore _events = new();
    private readonly ScriptedBank _bank = new();
    private readonly IFundHoldSchedule _schedule;
    private readonly Func<ValueTask> _dispose;
    private Harness _process;

    private LedgerWorld(Func<IJournalStore> openBook, IFundHoldSchedule schedule, Func<IJournalStore, IJournalStore>? fault, Func<ValueTask> dispose)
    {
        _openBook = openBook;
        _schedule = schedule;
        _fault = fault ?? (book => book);
        _dispose = dispose;
        _process = Start();
    }

    public static string PostgresConnection =>
        Environment.GetEnvironmentVariable(PostgresVariable) is { Length: > 0 } configured ? configured : DefaultPostgres;

    public static bool PostgresAvailable => RequiresInfraFactAttribute.IsReachable(new NpgsqlConnectionStringBuilder(PostgresConnection).Port);

    public BookObserver Observer { get; } = new();

    public FakeTime Time { get; } = new(Harness.Start);

    public IJournalStore Book => _process.Journals;

    /// <summary><paramref name="fault"/> wraps the book every process writes to, so a test can put a known bug between the Ledger and the store.</summary>
    public static async Task<LedgerWorld> StartAsync(BookKind kind, Func<IJournalStore, IJournalStore>? fault = null)
    {
        if (kind == BookKind.Memory)
        {
            var book = new InMemoryJournalStore();
            return new LedgerWorld(() => book, new InMemoryFundHoldSchedule(), fault, () => ValueTask.CompletedTask);
        }

        var schema = $"ledger_model_{Guid.NewGuid():N}";
        var admin = NpgsqlDataSource.Create(PostgresConnection);
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {schema}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        var data = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(PostgresConnection) { SearchPath = schema }.ConnectionString);
        await PostgresJournalStore.EnsureAsync(data, default);
        await PostgresFundHoldSchedule.EnsureAsync(data, default);
        return new LedgerWorld(() => new PostgresJournalStore(data), new PostgresFundHoldSchedule(data), fault, async () =>
        {
            await data.DisposeAsync();
            await using (var drop = admin.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await admin.DisposeAsync();
        });
    }

    public void Restart() => _process = Start();

    private Harness Start() =>
        new(_fault(new ObservedBook(_openBook(), Observer)), tenants: Universe.Catalog, events: _events, bank: _bank, time: Time, schedule: _schedule);

    public async Task<(Observed First, Observed Second)> RaceAsync(Step first, Step second, LedgerModel model)
    {
        var race = new RaceBarrier(2);
        Observer.Race = race;
        try
        {
            var a = Task.Run(() => race.RunAsync(0, () => SendAsync(first, model)));
            var b = Task.Run(() => race.RunAsync(1, () => SendAsync(second, model)));
            await Task.WhenAll(a, b);
            return (await a, await b);
        }
        finally
        {
            Observer.Race = null;
        }
    }

    /// <summary>Sends a step to the Ledger in its own scope, naming each card, hold and payout by the id the model holds for its slot.</summary>
    public Task<Observed> SendAsync(Step step, LedgerModel model) => step switch
    {
        FundStep s => Answer(Send<FundWalletCommand, Unit>(new(s.Wallet.TenantId, s.Wallet.CustomerId, s.Wallet.CurrencyCode, s.Amount, s.Key))),
        AuthorizeStep s => Created(Send<AuthorizeCardCommand, Guid>(new(s.Wallet.TenantId, s.Wallet.CustomerId, s.Wallet.CurrencyCode, s.Amount, s.Merchant, s.Key))),
        CaptureCardStep s => Answer(Send<CaptureCardCommand, Unit>(new(model.Cards[s.Card].Id, s.Amount, s.Key, s.OverCaptureBasisPoints))),
        SettleCardStep s => Answer(Send<SettleCardCommand, Unit>(new(model.Cards[s.Card].Id, s.Key))),
        ReverseCardStep s => Answer(Send<ReverseCardCommand, Unit>(new(model.Cards[s.Card].Id, s.Key))),
        RefundCardStep s => Answer(Send<RefundCardCommand, Unit>(new(model.Cards[s.Card].Id, s.Key))),
        PlaceHoldStep s => Created(Send<PlaceFundHoldCommand, Guid>(
            new(s.Wallet.TenantId, s.Wallet.CustomerId, s.Wallet.CurrencyCode, s.Amount, s.Merchant, s.ExpiresInSeconds, s.Key))),
        CaptureHoldStep s => Answer(Send<CaptureFundHoldCommand, Unit>(new(model.Holds[s.Hold].Id, s.Amount, s.Key))),
        ReleaseHoldStep s => Answer(Send<ReleaseFundHoldCommand, Unit>(new(model.Holds[s.Hold].Id, s.Key))),
        PayoutStep s => Created(Send<RequestPayoutCommand, Guid>(new(s.Wallet.TenantId, s.Wallet.CustomerId, s.Wallet.CurrencyCode, s.Amount, Universe.Destination, s.Key))),
        BankEventStep s => Answer(Send<ApplyBankEventCommand, Unit>(new(
            s.Outcome switch { BankOutcome.Created => Lab.Banking.BankEventTypes.Created, BankOutcome.Settled => Lab.Banking.BankEventTypes.Settled, _ => Lab.Banking.BankEventTypes.Failed },
            model.Payouts[s.Payout].Id.ToString("N"), "tr_model", s.Amount, model.Payouts[s.Payout].Wallet.CurrencyCode, s.Key))),
        ExpireStep => ExpireAsync(),
        _ => throw new InvalidOperationException($"The world does not know the step {step}."),
    };

    public async Task<TAggregate?> LoadAsync<TAggregate>(Guid id)
        where TAggregate : AggregateRoot<Guid>
    {
        await using var scope = _process.Sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAggregateRepository<TAggregate, Guid>>().LoadAsync(id, default);
    }

    public ValueTask DisposeAsync() => _dispose();

    private async Task<Observed> ExpireAsync()
    {
        await using var scope = _process.Sp.CreateAsyncScope();
        var expired = await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default);
        return new Observed(true, expired, null, $"expired {expired}");
    }

    private async Task<Result<TResult>> Send<TCommand, TResult>(TCommand command)
        where TCommand : ICommand<TResult>
    {
        var process = _process;
        await using var scope = process.Sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private static async Task<Observed> Answer(Task<Result<Unit>> sent)
    {
        var result = await sent;
        return new Observed(result.IsSuccess, 0, null, result.IsSuccess ? "ok" : result.Error.Code);
    }

    private static async Task<Observed> Created(Task<Result<Guid>> sent)
    {
        var result = await sent;
        return result.IsSuccess ? new Observed(true, 0, result.Value, "ok") : new Observed(false, 0, null, result.Error.Code);
    }
}
