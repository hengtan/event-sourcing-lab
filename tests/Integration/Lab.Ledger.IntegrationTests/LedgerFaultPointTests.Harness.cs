using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Application;
using Lab.Auth;
using Lab.Banking;
using Lab.CardNetwork;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// What the fault point tests stand on: processes that are whole Ledger hosts with nothing shared in memory, the fault that stops one of
/// them, the requests a case sends, and the check that the book and the streams tell the same story at the end.
/// </summary>
public sealed partial class LedgerFaultPointTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const string Tenant = "uk";
    private const string Ccy = "GBP";
    private const string Ok = "ok";
    private const int HoldSeconds = 600;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PastLease = LedgerIdempotencyOptions.Default.Lease + TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PastDue = TimeSpan.FromSeconds(HoldSeconds + 1);
    private static readonly AuthSettings Settings = new(new string('f', 48));
    private static readonly InMemoryCardDirectory Cards = new();

    public enum FaultMode { Crash, Pause }

    /// <summary>
    /// Fires once, the first time the process reaches <paramref name="point"/> after <paramref name="skip"/> earlier visits. A crash waits
    /// on a delay nobody ends while the test runs, so nothing after the point happens in that process; a pause waits for the test to let it
    /// go. Burying a crashed process ends the wait with an exception, so its request unwinds without ever running the rest.
    /// </summary>
    private sealed class ScriptedFault(LedgerFaultPoint point, FaultMode mode, int skip = 0) : IFaultPoint, IDisposable
    {
        private readonly CancellationTokenSource _dead = new();
        private int _visits;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ReachAsync(LedgerFaultPoint at, Guid aggregateId, CancellationToken ct)
        {
            if (at != point || Interlocked.Increment(ref _visits) != skip + 1)
            {
                return;
            }

            Reached.TrySetResult();
            await (mode == FaultMode.Crash ? Task.Delay(Timeout.Infinite, _dead.Token) : Resume.Task);
        }

        public Task BuryAsync() => _dead.CancelAsync();

        public void Dispose() => _dead.Dispose();
    }

    /// <summary>Each process reads its own clock, so one of them can be past a lease or a due time while another is not.</summary>
    private sealed class Clock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + ahead;
    }

    private sealed class StubBank : IBankingProvider
    {
        public bool Open { get; set; } = true;

        public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) => Open
            ? Task.FromResult(new BankTransfer($"tr-{request.Reference}", request.Reference, BankTransferStatus.Pending, request.AmountMinor, request.Currency))
            : throw new BankUnavailableException("The stub bank is closed.");

        public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) => Task.FromResult<BankTransfer?>(null);

        public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BankStatementLine>>([]);
    }

    private sealed class Process(WebApplicationFactory<Program> factory) : IAsyncDisposable
    {
        public HttpClient Client { get; } = factory.CreateClient();

        public IServiceProvider Services => factory.Services;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
        }
    }

    /// <summary>A Ledger host of its own against EventStoreDB and Postgres. The expiry worker and the key sweeper stay off, so only the test moves anything.</summary>
    private static Process Start(Book book, TimeSpan ahead = default, IFaultPoint? fault = null) =>
        new(new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey)
                .UseSetting("EventStore:Provider", "EventStoreDb")
                .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
                .UseSetting("Postgres:ConnectionString", Postgres)
                .UseSetting("Holds:ExpiryWorker", "false")
                .UseSetting("Ledger:Idempotency:Sweeper", "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IBankingProvider>(book.Bank);
                s.AddSingleton<TimeProvider>(new Clock(ahead));
                s.AddSingleton<ICardDirectory>(Cards);
                if (fault is not null)
                {
                    s.AddSingleton(fault);
                }
            });
        }));

    private static string Token(string subject, string role) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromHours(1), Tenant).Value;

    private static string Staff => Token("bank", LabRoles.Service);

    private static string NewKey() => Guid.NewGuid().ToString();

    private static Func<HttpRequestMessage> Post(string url, string token, object? body, string key) => () =>
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", key);
        return request;
    };

    /// <summary>
    /// An answer as the caller sees it. <see cref="What"/> is the state the resource is in when the answer is a success and the error code
    /// when it is a refusal, so a whole exchange reads as "200 Captured" or "409 card.already_closed".
    /// </summary>
    private sealed record Answer(int Status, string? Location, string? ContentType, byte[] Body, bool Replayed, string What)
    {
        public bool Succeeded => Status is >= 200 and < 300;

        public override string ToString() => Status == 0 ? What : $"{Status} {What}";
    }

    private static async Task<Answer> SendAsync(HttpClient client, Func<HttpRequestMessage> request)
    {
        using var response = await client.SendAsync(request());
        var body = await response.Content.ReadAsByteArrayAsync();
        return new Answer(
            (int)response.StatusCode,
            response.Headers.Location?.ToString(),
            response.Content.Headers.ContentType?.ToString(),
            body,
            response.Headers.TryGetValues("Idempotency-Replayed", out var values) && values.Contains("true"),
            Describe(response.IsSuccessStatusCode, body));
    }

    private static string Describe(bool success, byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty(success ? "status" : "title", out var value) ? value.GetString() ?? string.Empty : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static Func<Process, Task<Answer>> Http(Call call) => process => SendAsync(process.Client, call.Request);

    /// <summary>Sends a request the setup of a case depends on and returns where its resource is read.</summary>
    private static async Task<string> MustAsync(Process process, Call call)
    {
        var answer = await SendAsync(process.Client, call.Request);
        answer.Succeeded.ShouldBeTrue(answer.ToString());
        return call.Resource;
    }

    /// <summary>What a process that was buried answered in the end: never a success, since everything after the fault point was skipped.</summary>
    private static Task<int> LateAsync(Task<Answer> lost) =>
        lost.ContinueWith(t => t.IsCompletedSuccessfully ? t.Result.Status : -1, TaskScheduler.Default);

    /// <summary>One keyed request: its key, how to send it again, and where the resource it acts on is read.</summary>
    private sealed record Call(string Key, Func<HttpRequestMessage> Request, string Resource);

    /// <summary>The money one case works on: a fresh customer, merchant and bank, and every aggregate the case may have created.</summary>
    private sealed class Book
    {
        public DateTimeOffset Start { get; } = DateTimeOffset.UtcNow;

        public Guid Customer { get; } = Guid.NewGuid();

        public string Merchant { get; } = "fp" + Guid.NewGuid().ToString("N")[..10];

        public StubBank Bank { get; } = new();

        public List<Guid> Payments { get; } = [];

        public List<Guid> Holds { get; } = [];

        public List<Guid> Deposits { get; } = [];

        public List<Guid> Payouts { get; } = [];

        public List<string> Fundings { get; } = [];

        private string CustomerToken => Token(Customer.ToString(), LabRoles.Customer);

        public async Task FundAsync(Process process, long amount)
        {
            var key = NewKey();
            (await SendAsync(process.Client, Post("/wallets/fund", Staff, new FundWalletRequest(Customer, Ccy, amount), key))).Status.ShouldBe(201);
            Fundings.Add($"fund:{Tenant}:{key}");
        }

        public Call Authorization(long amount)
        {
            var key = NewKey();
            var id = DerivedId.For("card-payment", Tenant, key);
            Payments.Add(id);
            return new(key, Post("/card-payments", CustomerToken, new AuthorizeCardRequest(Customer, Ccy, amount, Merchant), key), $"/card-payments/{id}");
        }

        public Call Placement(long amount)
        {
            var key = NewKey();
            var id = FundHoldIds.For(Tenant, key);
            Holds.Add(id);
            return new(key, Post("/fund-holds", CustomerToken, new PlaceFundHoldRequest(Customer, Ccy, amount, Merchant, HoldSeconds), key), $"/fund-holds/{id}");
        }

        public Call Opening(long principal, int termDays = 30)
        {
            var key = NewKey();
            var id = DerivedId.For("term-deposit", Tenant, key);
            Deposits.Add(id);
            return new(key, Post("/deposits", CustomerToken, new OpenDepositRequest(Customer, Ccy, principal, termDays, 250, Merchant), key), $"/deposits/{id}");
        }

        public Call PayoutRequest(long amount)
        {
            var key = NewKey();
            var id = DerivedId.For("payout", Tenant, key);
            Payouts.Add(id);
            return new(key, Post("/payouts", CustomerToken, new RequestPayoutRequest(Customer, Ccy, amount, "GB29NWBK60161331926819"), key), $"/payouts/{id}");
        }

        /// <summary>A step on something that already exists. The bank's routes take the bank's token, the others the customer's.</summary>
        public Call Step(string resource, string action, object? body = null, bool staff = false)
        {
            var key = NewKey();
            return new(key, Post($"{resource}/{action}", staff ? Staff : CustomerToken, body, key), resource);
        }

        public Call Capture(string resource, long amount) => Step(resource, "capture", new { amountMinor = amount }, staff: true);

        public async Task<Answer> ViewAsync(Process process, string resource) => await SendAsync(process.Client, () =>
        {
            var get = new HttpRequestMessage(HttpMethod.Get, resource);
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CustomerToken);
            return get;
        });

        /// <summary>The row the expiry worker would claim for a hold, read from the hold itself.</summary>
        public async Task<FundHoldDue> DueAsync(Process process, string hold)
        {
            var placed = JsonSerializer.Deserialize<FundHoldResponse>((await ViewAsync(process, hold)).Body, JsonSerializerOptions.Web)!;
            return new FundHoldDue(placed.HoldId, Tenant, Customer, Ccy, placed.AmountMinor, Merchant, placed.PlacedAt, placed.ExpiresAt);
        }

        /// <summary>
        /// A deposit whose opening died right after its event number <paramref name="events"/>: opened and never funded, or funded and
        /// never activated. Only a process that stopped there leaves one, so one is stopped there.
        /// </summary>
        public async Task<string> StuckDepositAsync(int events)
        {
            var opening = Opening(1_000_00);
            using var fault = new ScriptedFault(LedgerFaultPoint.AfterEventAppend, FaultMode.Crash, skip: events - 1);
            await using var dying = LedgerFaultPointTests.Start(this, fault: fault);
            var lost = Task.Run(() => SendAsync(dying.Client, opening.Request));
            await fault.Reached.Task.WaitAsync(Patience);
            await fault.BuryAsync();
            (await LateAsync(lost)).ShouldNotBeInRange(200, 299);
            return opening.Resource;
        }
    }

    private static async Task<string> Send<TCommand, TResult>(IServiceProvider services, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
        return result.IsSuccess ? Ok : result.Error.Code;
    }

    private static async Task<T?> Load<T>(IServiceProvider services, Guid id) where T : AggregateRoot<Guid>
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAggregateRepository<T, Guid>>().LoadAsync(id, default);
    }

    private static async Task<List<object>> Events(IServiceProvider services, string category, Guid id) =>
        [.. (await services.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(category, id), 0, default)).Select(e => e.Data)];

    private static async Task<List<string>> References(IServiceProvider services, Guid id)
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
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

    private sealed record KeyRow(string Status, string[] Journals, byte[]? Body);

    private static async Task<KeyRow?> KeyOf(IServiceProvider services, string key)
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT status, journal_references, response_body FROM ledger_idempotency WHERE tenant_id = @t AND idem_key = @k");
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("k", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new KeyRow(reader.GetString(0), reader.GetFieldValue<string[]>(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2))
            : null;
    }

    private static async Task<long> CountOf(IServiceProvider services, string reference)
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT count(*) FROM ledger_journals WHERE tenant_id = @t AND reference = @r");
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("r", reference);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// The journal each event in a stream stands for, rebuilt with the same <see cref="Books"/> the handlers use. A deposit cancelled while
    /// still Opened may still have had its principal locked by a request that decided earlier; then its cancellation stands for that lock
    /// and for the refund that returns it, and for nothing otherwise.
    /// </summary>
    private static async Task<List<Journal>> ExpectedJournalsAsync(IServiceProvider services, Book book)
    {
        var at = book.Start;
        var expected = new List<Journal>();
        void Add(Result<Journal> journal) => expected.Add(journal.Value);

        foreach (var id in book.Payments)
        {
            var events = await Events(services, LedgerServices.CardCategory, id);
            if (await Load<CardPayment>(services, id) is not { } p)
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
            var events = await Events(services, LedgerServices.FundHoldCategory, id);
            if (await Load<FundHold>(services, id) is not { } h)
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
            var events = await Events(services, LedgerServices.DepositCategory, id);
            if (await Load<TermDeposit>(services, id) is not { } d)
            {
                continue;
            }

            var cancelled = events.OfType<TermDepositCancelled>().SingleOrDefault();
            var lockedBehindTheCancellation = cancelled is { WasFunded: false }
                && await services.GetRequiredService<IJournalStore>().ByReferenceAsync(Tenant, Books.DepositFundReference(id), default) is not null;
            if (events.OfType<TermDepositFunded>().Any() || lockedBehindTheCancellation)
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

            if (cancelled is { WasFunded: true } || lockedBehindTheCancellation)
            {
                Add(Books.RefundPrincipal(d, at));
            }
        }

        foreach (var id in book.Payouts)
        {
            var events = await Events(services, LedgerServices.PayoutCategory, id);
            if (await Load<Payout>(services, id) is not { } p)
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
    private static async Task AssertBookAndStreamsAgreeAsync(IServiceProvider services, Book book)
    {
        var categories = book.Payments.Select(id => (LedgerServices.CardCategory, id))
            .Concat(book.Holds.Select(id => (LedgerServices.FundHoldCategory, id)))
            .Concat(book.Deposits.Select(id => (LedgerServices.DepositCategory, id)))
            .Concat(book.Payouts.Select(id => (LedgerServices.PayoutCategory, id)));
        var aggregateReferences = new List<string>();
        foreach (var (category, id) in categories)
        {
            var types = (await Events(services, category, id)).Select(e => e.GetType().Name).ToList();
            types.ShouldBe(types.Distinct().ToList(), $"stream {category}-{id} holds an event twice");
            aggregateReferences.AddRange(await References(services, id));
        }

        var journals = services.GetRequiredService<IJournalStore>();
        var expected = await ExpectedJournalsAsync(services, book);
        aggregateReferences.ShouldBe(expected.Select(j => j.Reference).ToList(), ignoreOrder: true, "the journals of the case's aggregates are not the ones their events stand for");
        foreach (var journal in expected)
        {
            var posted = await journals.ByReferenceAsync(Tenant, journal.Reference, default);
            posted.ShouldNotBeNull($"{journal.Reference} has an event and no journal");
            JournalRules.SameLines(posted, journal).ShouldBeTrue($"{journal.Reference} in the book is not what its event says");
        }

        var data = services.GetRequiredService<NpgsqlDataSource>();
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
