using Lab.Application;
using Lab.Banking;
using Lab.CardNetwork;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Every money command of the ledger, stopped at every named <see cref="LedgerFaultPoint"/> against EventStoreDB and Postgres while a
/// rival command on the same money runs in another process. A crash never comes back and the command is retried by a fresh process; a
/// pause lets the rival finish first and then resumes. Either way the book and the streams must end up telling the same story: every
/// journal is explained by exactly one event, every event by exactly one journal, and every stored balance equals its postings.
/// </summary>
public sealed class LedgerFaultPointTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const string Tenant = "uk";
    private const string Ccy = "GBP";
    private const string Ok = "ok";
    private const int HoldSeconds = 600;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly InMemoryCardDirectory Cards = new();
    private static readonly Lazy<Task> Schema = new(EnsureSchemaAsync);

    public enum FaultMode { Crash, Pause }

    /// <summary>
    /// Fires once, at the first time the process reaches <paramref name="point"/>. A crash waits on a task nobody will ever complete, so
    /// nothing after the point runs in that process again; a pause waits for the test to let it go.
    /// </summary>
    private sealed class ScriptedFault(LedgerFaultPoint point, FaultMode mode) : IFaultPoint
    {
        private int _fired;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ReachAsync(LedgerFaultPoint at, Guid aggregateId, CancellationToken ct)
        {
            if (at != point || Interlocked.Exchange(ref _fired, 1) == 1)
            {
                return;
            }

            Reached.TrySetResult();
            await (mode == FaultMode.Crash ? new TaskCompletionSource().Task : Resume.Task);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubBank : IBankingProvider
    {
        public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) =>
            Task.FromResult(new BankTransfer($"tr-{request.Reference}", request.Reference, BankTransferStatus.Pending, request.AmountMinor, request.Currency));

        public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) => Task.FromResult<BankTransfer?>(null);

        public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BankStatementLine>>([]);
    }

    private static async Task EnsureSchemaAsync()
    {
        await using var data = NpgsqlDataSource.Create(Postgres);
        await PostgresJournalStore.EnsureAsync(data, default);
        await PostgresFundHoldSchedule.EnsureAsync(data, default);
        await PostgresOpsStore.EnsureAsync(data, default);
    }

    private static async Task<ServiceProvider> StartAsync(DateTimeOffset now, IFaultPoint? fault = null)
    {
        await Schema.Value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EventStore:Provider"] = "EventStoreDb",
            ["EventStore:ConnectionString"] = RequiresInfraFactAttribute.EventStoreConnection,
            ["Postgres:ConnectionString"] = Postgres,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<TimeProvider>(new Clock(now));
        services.AddLedgerApplication();
        services.AddLedgerInfrastructure(configuration);
        services.AddSingleton<IBankingProviderRegistry>(new SingleBankRegistry(new StubBank()));
        services.AddSingleton<ICardDirectory>(Cards);
        if (fault is not null)
        {
            services.AddSingleton(fault);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<string> Send<TCommand, TResult>(ServiceProvider sp, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = sp.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
        return result.IsSuccess ? Ok : result.Error.Code;
    }

    private static async Task<TResult> Must<TCommand, TResult>(ServiceProvider sp, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = sp.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    private static async Task<string> Expire(ServiceProvider sp, FundHoldDue due)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().ProcessAsync(due, default) ?? "pending";
    }

    private static string Key() => Guid.NewGuid().ToString();

    /// <summary>The money one case works on: a fresh customer and merchant, and every aggregate the case may have created.</summary>
    private sealed class Book(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; } = start;

        public Guid Customer { get; } = Guid.NewGuid();

        public string Merchant { get; } = "fp" + Guid.NewGuid().ToString("N")[..10];

        public List<Guid> Payments { get; } = [];

        public List<Guid> Holds { get; } = [];

        public List<Guid> Deposits { get; } = [];

        public List<Guid> Payouts { get; } = [];

        public List<string> Fundings { get; } = [];

        public async Task FundAsync(ServiceProvider sp, long amount)
        {
            var key = Key();
            await Must<FundWalletCommand, Unit>(sp, new FundWalletCommand(Tenant, Customer, Ccy, amount, key));
            Fundings.Add($"fund:{Tenant}:{key}");
        }

        public AuthorizeCardCommand Authorization(long amount)
        {
            var command = new AuthorizeCardCommand(Tenant, Customer, Ccy, amount, Merchant, Key());
            Payments.Add(DerivedId.For("card-payment", Tenant, command.IdempotencyKey));
            return command;
        }

        public PlaceFundHoldCommand Placement(long amount)
        {
            var command = new PlaceFundHoldCommand(Tenant, Customer, Ccy, amount, Merchant, HoldSeconds, Key());
            Holds.Add(FundHoldIds.For(Tenant, command.IdempotencyKey));
            return command;
        }

        public OpenDepositCommand Opening(long principal)
        {
            var command = new OpenDepositCommand(Tenant, Customer, Ccy, principal, 30, 250, Merchant, Key());
            Deposits.Add(DerivedId.For("term-deposit", Tenant, command.IdempotencyKey));
            return command;
        }

        public RequestPayoutCommand PayoutRequest(long amount)
        {
            var command = new RequestPayoutCommand(Tenant, Customer, Ccy, amount, "GB29NWBK60161331926819", Key());
            Payouts.Add(DerivedId.For("payout", Tenant, command.IdempotencyKey));
            return command;
        }
    }

    /// <summary>
    /// What a case runs once its setup is in the book. The victim is the command the fault stops; the rival races it on the same money
    /// from another process. Each process may run at its own time, so the expiry worker can be past the due time while a capture is not.
    /// </summary>
    private sealed record Race(
        Func<ServiceProvider, Task<string>> Victim,
        Func<ServiceProvider, Task<string>> Rival,
        TimeSpan VictimAt = default,
        TimeSpan RivalAt = default,
        TimeSpan RestartAt = default);

    private static readonly LedgerFaultPoint[] WritePath = [LedgerFaultPoint.AfterJournalPost, LedgerFaultPoint.BeforeEventAppend, LedgerFaultPoint.AfterEventAppend];

    private static readonly TimeSpan PastDue = TimeSpan.FromSeconds(HoldSeconds + 1);

    /// <summary>
    /// Every money command, with the setup it needs and the rival that competes with it for the same money. Capture and reverse also leave
    /// a second authorization on the same hold account, so a close that wrongly moves money twice is not stopped by the hold running dry.
    /// </summary>
    private static readonly Dictionary<string, (LedgerFaultPoint[] Points, Func<ServiceProvider, Book, Task<Race>> Arrange)> Commands = new()
    {
        ["authorizeCard"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var victim = b.Authorization(60_00);
            var rival = b.Authorization(60_00);
            return new(p => Send<AuthorizeCardCommand, Guid>(p, victim), p => Send<AuthorizeCardCommand, Guid>(p, rival));
        }),
        ["captureCard"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            var capture = new CaptureCardCommand(id, 25_00, Key());
            var reverse = new ReverseCardCommand(id, Key());
            return new(p => Send<CaptureCardCommand, Unit>(p, capture), p => Send<ReverseCardCommand, Unit>(p, reverse));
        }),
        ["reverseCard"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            var reverse = new ReverseCardCommand(id, Key());
            var capture = new CaptureCardCommand(id, 25_00, Key());
            return new(p => Send<ReverseCardCommand, Unit>(p, reverse), p => Send<CaptureCardCommand, Unit>(p, capture));
        }),
        ["settleCard"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            await Must<CaptureCardCommand, Unit>(sp, new CaptureCardCommand(id, 25_00, Key()));
            var settle = new SettleCardCommand(id, Key());
            var refund = new RefundCardCommand(id, Key());
            return new(p => Send<SettleCardCommand, Unit>(p, settle), p => Send<RefundCardCommand, Unit>(p, refund));
        }),
        ["refundCard"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<AuthorizeCardCommand, Guid>(sp, b.Authorization(40_00));
            await Must<CaptureCardCommand, Unit>(sp, new CaptureCardCommand(id, 25_00, Key()));
            var refund = new RefundCardCommand(id, Key());
            var settle = new SettleCardCommand(id, Key());
            return new(p => Send<RefundCardCommand, Unit>(p, refund), p => Send<SettleCardCommand, Unit>(p, settle));
        }),
        ["placeFundHold"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var victim = b.Placement(60_00);
            var rival = b.Placement(60_00);
            return new(p => Send<PlaceFundHoldCommand, Guid>(p, victim), p => Send<PlaceFundHoldCommand, Guid>(p, rival));
        }),
        ["captureFundHold"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<PlaceFundHoldCommand, Guid>(sp, b.Placement(40_00));
            var capture = new CaptureFundHoldCommand(id, 25_00, Key());
            var release = new ReleaseFundHoldCommand(id, Key());
            return new(p => Send<CaptureFundHoldCommand, Unit>(p, capture), p => Send<ReleaseFundHoldCommand, Unit>(p, release));
        }),
        ["releaseFundHold"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var id = await Must<PlaceFundHoldCommand, Guid>(sp, b.Placement(40_00));
            var release = new ReleaseFundHoldCommand(id, Key());
            var capture = new CaptureFundHoldCommand(id, 25_00, Key());
            return new(p => Send<ReleaseFundHoldCommand, Unit>(p, release), p => Send<CaptureFundHoldCommand, Unit>(p, capture));
        }),
        ["expireFundHold"] = ([LedgerFaultPoint.ExpiryBeforeClose, .. WritePath], async (sp, b) =>
        {
            await b.FundAsync(sp, 100_00);
            var place = b.Placement(40_00);
            var id = await Must<PlaceFundHoldCommand, Guid>(sp, place);
            var due = new FundHoldDue(id, Tenant, b.Customer, Ccy, place.AmountMinor, b.Merchant, b.Start, b.Start.AddSeconds(HoldSeconds));
            var capture = new CaptureFundHoldCommand(id, 25_00, Key());
            return new(p => Expire(p, due), p => Send<CaptureFundHoldCommand, Unit>(p, capture), VictimAt: PastDue, RestartAt: PastDue);
        }),
        ["openDeposit"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 1_500_00);
            var victim = b.Opening(1_000_00);
            var rival = b.Opening(1_000_00);
            return new(p => Send<OpenDepositCommand, Guid>(p, victim), p => Send<OpenDepositCommand, Guid>(p, rival));
        }),
        ["redeemDeposit"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 1_500_00);
            var id = await Must<OpenDepositCommand, Guid>(sp, b.Opening(1_000_00));
            var victim = new RedeemDepositCommand(id, Key());
            var rival = new RedeemDepositCommand(id, Key());
            return new(p => Send<RedeemDepositCommand, Unit>(p, victim), p => Send<RedeemDepositCommand, Unit>(p, rival));
        }),
        ["requestPayout"] = (WritePath, async (sp, b) =>
        {
            await b.FundAsync(sp, 300_00);
            var victim = b.PayoutRequest(200_00);
            var rival = b.PayoutRequest(200_00);
            return new(p => Send<RequestPayoutCommand, Guid>(p, victim), p => Send<RequestPayoutCommand, Guid>(p, rival));
        }),
    };

    public static TheoryData<string, LedgerFaultPoint, FaultMode> Matrix()
    {
        var data = new TheoryData<string, LedgerFaultPoint, FaultMode>();
        foreach (var (command, (points, _)) in Commands)
        {
            foreach (var point in points)
            {
                data.Add(command, point, FaultMode.Crash);
                data.Add(command, point, FaultMode.Pause);
            }
        }

        return data;
    }

    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(Matrix))]
    public async Task A_money_command_stopped_at_a_fault_point_while_a_rival_runs_leaves_book_and_streams_in_agreement(
        string command, LedgerFaultPoint point, FaultMode mode)
    {
        var book = new Book(DateTimeOffset.UtcNow);
        Race race;
        await using (var setup = await StartAsync(book.Start))
        {
            race = await Commands[command].Arrange(setup, book);
        }

        var fault = new ScriptedFault(point, mode);
        var victimProcess = await StartAsync(book.Start + race.VictimAt, fault);
        var victim = Task.Run(() => race.Victim(victimProcess));
        var first = await Task.WhenAny(fault.Reached.Task, victim).WaitAsync(Patience);
        first.ShouldBe(fault.Reached.Task, $"{command} finished ({(victim.IsCompleted ? await victim : "?")}) without reaching {point}");

        string rivalAnswer;
        await using (var rivalProcess = await StartAsync(book.Start + race.RivalAt))
        {
            rivalAnswer = await race.Rival(rivalProcess).WaitAsync(Patience);
        }

        if (mode == FaultMode.Pause)
        {
            fault.Resume.SetResult();
            (await victim.WaitAsync(Patience)).ShouldNotBe("aggregate.concurrency", $"the rival answered {rivalAnswer}");
        }

        await victimProcess.DisposeAsync();

        await using var restarted = await StartAsync(book.Start + race.RestartAt);
        var retried = await race.Victim(restarted).WaitAsync(Patience);
        var again = await race.Victim(restarted).WaitAsync(Patience);
        await race.Rival(restarted).WaitAsync(Patience);

        retried.ShouldNotBe("aggregate.concurrency", $"the rival answered {rivalAnswer}");
        (again == Ok).ShouldBe(retried == Ok, $"a second retry flipped from {retried} to {again}");
        await AssertBookAndStreamsAgreeAsync(restarted, book);
    }

    /// <summary>
    /// The deterministic version of the race the card suite could only hit by chance: the reverse posts its close and stops, the network's
    /// capture passes every check on a payment that is still Authorized, the book refuses its lines, the capture records the reversal the
    /// book already holds and the clearing becomes a card.unapplied item. The reverse then resumes and still answers success.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_network_capture_refused_by_the_book_after_passing_every_check_opens_card_unapplied()
    {
        var book = new Book(DateTimeOffset.UtcNow);
        var token = "tok-" + Guid.NewGuid().ToString("N");
        var networkRef = "nr-" + Guid.NewGuid().ToString("N");
        Cards.Register(token, new CardHolder(Tenant, book.Customer));
        var paymentId = CardNetworkProcessor.PaymentIdFor(Tenant, networkRef);
        book.Payments.Add(paymentId);
        await using (var setup = await StartAsync(book.Start))
        {
            await book.FundAsync(setup, 100_00);
            await using var scope = setup.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<CardNetworkProcessor>()
                .ApplyAsync(new NetworkAuthorization(networkRef, token, 40_00, Ccy, book.Merchant), default)).ShouldBe(NetworkOutcome.Applied);
        }

        var fault = new ScriptedFault(LedgerFaultPoint.AfterJournalPost, FaultMode.Pause);
        await using var reverser = await StartAsync(book.Start, fault);
        var reverse = Task.Run(() => Send<ReverseCardCommand, Unit>(reverser, new ReverseCardCommand(paymentId, Key())));
        await fault.Reached.Task.WaitAsync(Patience);

        await using var network = await StartAsync(book.Start);
        NetworkOutcome clearing;
        await using (var scope = network.CreateAsyncScope())
        {
            clearing = await scope.ServiceProvider.GetRequiredService<CardNetworkProcessor>()
                .ApplyAsync(Tenant, new NetworkClearing("clr-" + Guid.NewGuid().ToString("N"), networkRef, 25_00, Ccy), default);
        }

        fault.Resume.SetResult();

        clearing.ShouldBe(NetworkOutcome.Flagged);
        (await reverse.WaitAsync(Patience)).ShouldBe(Ok);
        var unapplied = await network.GetRequiredService<IOpsStore>()
            .GetAsync(OpsItem.IdFor(Tenant, NetworkOpsKinds.Unapplied, $"{networkRef}:clearing"), default);
        unapplied.ShouldNotBeNull();
        unapplied.Status.ShouldBe(OpsStatus.Open);
        unapplied.Detail.ShouldContain(CardErrors.AlreadyClosed.Code);
        (await Load<CardPayment>(network, LedgerServices.CardCategory, paymentId))!.Status.ShouldBe(CardPaymentStatus.Reversed);
        (await network.GetRequiredService<IJournalStore>().BalanceAsync(AccountCode.Wallet(Tenant, book.Customer, Ccy), default)).ShouldBe(100_00);
        await AssertBookAndStreamsAgreeAsync(network, book);
    }

    /// <summary>
    /// A payment closed in the book under the reference capture used before capture and reverse shared one, whose event never landed,
    /// is recorded from the book by the next command against EventStoreDB and Postgres: the reverse is refused, a later capture finds the
    /// payment already captured, and no second close is ever booked.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_close_under_the_legacy_capture_reference_is_adopted_from_the_real_book_before_anything_else_can_close_the_payment()
    {
        var book = new Book(DateTimeOffset.UtcNow);
        Guid id;
        await using (var setup = await StartAsync(book.Start))
        {
            await book.FundAsync(setup, 100_00);
            id = await Must<AuthorizeCardCommand, Guid>(setup, book.Authorization(40_00));
            var payment = (await Load<CardPayment>(setup, LedgerServices.CardCategory, id))!;
            var current = Books.Capture(payment, 25_00, 0, book.Start).Value;
            var legacy = Journal.Create(Books.LegacyCardCloseReferences(id)[0], Tenant, Ccy, current.Memo, current.At, current.Postings).Value;
            (await setup.GetRequiredService<IJournalStore>().PostAsync(legacy, default)).IsSuccess.ShouldBeTrue();
        }

        await using var restarted = await StartAsync(book.Start);
        (await Send<ReverseCardCommand, Unit>(restarted, new ReverseCardCommand(id, Key()))).ShouldBe(CardErrors.AlreadyClosed.Code);
        (await Send<CaptureCardCommand, Unit>(restarted, new CaptureCardCommand(id, 25_00, Key()))).ShouldBe("card.wrong_state");

        var adopted = (await Load<CardPayment>(restarted, LedgerServices.CardCategory, id))!;
        adopted.Status.ShouldBe(CardPaymentStatus.Captured);
        adopted.Captured.ShouldBe(25_00);
        (await References(restarted, id)).ShouldBe([$"card:{id}:authorize", $"card:{id}:capture"], ignoreOrder: true);
        (await restarted.GetRequiredService<IJournalStore>().BalanceAsync(AccountCode.Wallet(Tenant, book.Customer, Ccy), default)).ShouldBe(75_00);
    }

    private static async Task<T?> Load<T>(ServiceProvider sp, string category, Guid id) where T : AggregateRoot<Guid>
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAggregateRepository<T, Guid>>().LoadAsync(id, default);
    }

    private static async Task<List<object>> Events(ServiceProvider sp, string category, Guid id) =>
        [.. (await sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(category, id), 0, default)).Select(e => e.Data)];

    private static async Task<List<string>> References(ServiceProvider sp, Guid id)
    {
        await using var command = sp.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT reference FROM ledger_journals WHERE tenant_id = @t AND reference LIKE '%' || @id || '%'");
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("id", id.ToString());
        var references = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    /// <summary>The journal each event in a stream stands for, rebuilt with the same <see cref="Books"/> the handlers use.</summary>
    private static async Task<List<Journal>> ExpectedJournalsAsync(ServiceProvider sp, Book book)
    {
        var at = book.Start;
        var expected = new List<Journal>();
        void Add(Result<Journal> journal) => expected.Add(journal.Value);

        foreach (var id in book.Payments)
        {
            var events = await Events(sp, LedgerServices.CardCategory, id);
            if (await Load<CardPayment>(sp, LedgerServices.CardCategory, id) is not { } p)
            {
                continue;
            }

            Add(Books.Hold(p, at));
            if (events.OfType<CardCaptured>().Any())
            {
                Add(Books.Capture(p, p.Captured, 0, at));
            }

            if (events.OfType<CardReversed>().Any())
            {
                Add(Books.Release(p, at));
            }

            if (events.OfType<CardSettled>().Any())
            {
                Add(Books.Settle(p, at));
            }

            if (events.OfType<CardRefunded>().Any())
            {
                Add(Books.Refund(p, at));
            }
        }

        foreach (var id in book.Holds)
        {
            var events = await Events(sp, LedgerServices.FundHoldCategory, id);
            if (await Load<FundHold>(sp, LedgerServices.FundHoldCategory, id) is not { } h)
            {
                continue;
            }

            Add(Books.PlaceHold(h, at));
            if (events.OfType<FundHoldCaptured>().Any())
            {
                Add(Books.CaptureHold(h, h.Captured, at));
            }

            if (events.OfType<FundHoldReleased>().Any() || events.OfType<FundHoldExpired>().Any())
            {
                Add(Books.ReturnHold(h, events.OfType<FundHoldExpired>().Any(), at));
            }
        }

        foreach (var id in book.Deposits)
        {
            var events = await Events(sp, LedgerServices.DepositCategory, id);
            if (await Load<TermDeposit>(sp, LedgerServices.DepositCategory, id) is not { } d)
            {
                continue;
            }

            if (events.OfType<TermDepositFunded>().Any())
            {
                Add(Books.LockPrincipal(d, at));
            }

            if (events.OfType<TermDepositActivated>().Any() && Books.PayReward(d, at).Value is { } reward)
            {
                expected.Add(reward);
            }

            if (events.OfType<TermDepositRedeemed>().SingleOrDefault() is { } redeemed)
            {
                Add(Books.ReleasePrincipal(d, redeemed.Early, at));
            }

            if (events.OfType<TermDepositCancelled>().SingleOrDefault() is { WasFunded: true })
            {
                Add(Books.RefundPrincipal(d, at));
            }
        }

        foreach (var id in book.Payouts)
        {
            var events = await Events(sp, LedgerServices.PayoutCategory, id);
            if (await Load<Payout>(sp, LedgerServices.PayoutCategory, id) is not { } p)
            {
                continue;
            }

            Add(Books.HoldPayout(p, at));
            if (events.OfType<PayoutSettled>().Any())
            {
                Add(Books.SettlePayout(p, at));
            }

            if (events.OfType<PayoutFailed>().Any())
            {
                Add(Books.ReleasePayout(p, at));
            }
        }

        return expected;
    }

    /// <summary>
    /// The book and the streams tell the same story. No stream holds the same kind of event twice; every event stands for exactly one
    /// journal with exactly its lines; no journal of the case's aggregates or of the customer is left without an event; and every stored
    /// balance of the customer and the merchant equals the sum of its postings.
    /// </summary>
    private static async Task AssertBookAndStreamsAgreeAsync(ServiceProvider sp, Book book)
    {
        var categories = book.Payments.Select(id => (LedgerServices.CardCategory, id))
            .Concat(book.Holds.Select(id => (LedgerServices.FundHoldCategory, id)))
            .Concat(book.Deposits.Select(id => (LedgerServices.DepositCategory, id)))
            .Concat(book.Payouts.Select(id => (LedgerServices.PayoutCategory, id)));
        var aggregateReferences = new List<string>();
        foreach (var (category, id) in categories)
        {
            var types = (await Events(sp, category, id)).Select(e => e.GetType().Name).ToList();
            types.ShouldBe(types.Distinct().ToList(), $"stream {category}-{id} holds an event twice");
            aggregateReferences.AddRange(await References(sp, id));
        }

        var journals = sp.GetRequiredService<IJournalStore>();
        var expected = await ExpectedJournalsAsync(sp, book);
        aggregateReferences.ShouldBe(expected.Select(j => j.Reference).ToList(), ignoreOrder: true, "the journals of the case's aggregates are not the ones their events stand for");
        foreach (var journal in expected)
        {
            var posted = await journals.ByReferenceAsync(Tenant, journal.Reference, default);
            posted.ShouldNotBeNull($"{journal.Reference} has an event and no journal");
            JournalRules.SameLines(posted, journal).ShouldBeTrue($"{journal.Reference} in the book is not what its event says");
        }

        var data = sp.GetRequiredService<NpgsqlDataSource>();
        await using (var command = data.CreateCommand(
            """
            SELECT j.reference, count(*) OVER (PARTITION BY j.reference) FROM ledger_journals j
             WHERE j.tenant_id = @t AND EXISTS (SELECT 1 FROM ledger_postings p WHERE p.journal_id = j.id AND p.account LIKE '%' || @c || '%')
            """))
        {
            command.Parameters.AddWithValue("t", Tenant);
            command.Parameters.AddWithValue("c", book.Customer.ToString("N"));
            await using var reader = await command.ExecuteReaderAsync();
            var explained = expected.Select(j => j.Reference).Concat(book.Fundings).ToHashSet(StringComparer.Ordinal);
            while (await reader.ReadAsync())
            {
                reader.GetInt64(1).ShouldBe(1L, $"{reader.GetString(0)} is in the book more than once");
                explained.ShouldContain(reader.GetString(0), $"{reader.GetString(0)} moved the customer's money with no event behind it");
            }
        }

        await using (var command = data.CreateCommand(
            """
            SELECT p.account, sum(p.amount)::bigint FROM ledger_postings p
             WHERE p.account LIKE '%' || @c || '%' OR p.account LIKE '%:' || @m || ':%'
             GROUP BY p.account
            """))
        {
            command.Parameters.AddWithValue("c", book.Customer.ToString("N"));
            command.Parameters.AddWithValue("m", book.Merchant);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var account = reader.GetString(0);
                var stored = await journals.BalanceAsync(account, default);
                stored.ShouldBe(reader.GetInt64(1), $"{account} stores a balance its postings do not add up to");
                if (AccountCode.MustStayNonNegative(account))
                {
                    stored.ShouldBeGreaterThanOrEqualTo(0L, account);
                }
            }
        }
    }
}
