using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Banking;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// The Ledger's Idempotency-Key against EventStoreDB and Postgres. Each "process" is its own host with nothing shared in memory, so disposing
/// one and starting another is what a restart, or a retry that lands on another replica, looks like to the service.
/// </summary>
public sealed class DurableIdempotencyTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const string Tenant = "uk";
    private const string Ccy = "GBP";
    private static readonly AuthSettings Settings = new(new string('d', 48));

    public sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }

    public sealed class StubBank : IBankingProvider
    {
        public bool Open { get; set; } = true;

        public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) => Open
            ? Task.FromResult(new BankTransfer($"tr-{request.Reference}", request.Reference, BankTransferStatus.Pending, request.AmountMinor, request.Currency))
            : throw new BankUnavailableException("The stub bank is closed.");

        public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) => Task.FromResult<BankTransfer?>(null);

        public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BankStatementLine>>([]);
    }

    public enum KillPoint { BeforeTheJournalCommits, AfterTheJournalCommits }

    /// <summary>A book whose next post stops the process at <paramref name="point"/>: the request never returns, as if the process died there.</summary>
    private sealed class DyingBook(IJournalStore inner, KillPoint point, TaskCompletionSource reached, CancellationToken dead) : IJournalStore
    {
        public async Task<Lab.SharedKernel.Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
        {
            if (point == KillPoint.BeforeTheJournalCommits)
            {
                reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, dead);
            }

            var posted = await inner.PostAsync(journal, ct);
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, dead);
            return posted;
        }

        public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

        public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

        public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

        public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
    }

    /// <summary>A book whose next post waits for <paramref name="go"/>: the request is slow but alive, and carries on normally once let go.</summary>
    private sealed class SlowBook(IJournalStore inner, TaskCompletionSource reached, Task go) : IJournalStore
    {
        public async Task<Lab.SharedKernel.Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
        {
            reached.TrySetResult();
            await go.WaitAsync(ct);
            return await inner.PostAsync(journal, ct);
        }

        public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

        public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

        public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

        public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
    }

    private static Action<IServiceCollection> Slow(TaskCompletionSource reached, Task go) => s => s.Replace(ServiceDescriptor.Singleton<IJournalStore>(sp =>
        new SlowBook(new PostgresJournalStore(sp.GetRequiredService<NpgsqlDataSource>(), recordsIdempotency: true), reached, go)));

    private sealed class Process(WebApplicationFactory<Program> factory) : IAsyncDisposable
    {
        public HttpClient Client { get; } = factory.CreateClient();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
        }
    }

    private static Process Start(StubBank bank, Clock? clock = null, Action<IServiceCollection>? services = null, TimeSpan? lease = null) =>
        new(new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            if (lease is { } seconds)
            {
                b.UseSetting("Ledger:Idempotency:LeaseSeconds", seconds.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            b.UseSetting("Auth:SigningKey", Settings.SigningKey)
                .UseSetting("EventStore:Provider", "EventStoreDb")
                .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
                .UseSetting("Postgres:ConnectionString", Postgres)
                .UseSetting("Holds:ExpiryWorker", "false")
                .UseSetting("Ledger:Idempotency:Sweeper", "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IBankingProvider>(bank);
                if (clock is not null)
                {
                    s.AddSingleton<TimeProvider>(clock);
                }

                services?.Invoke(s);
            });
        }));

    private static string Token(string subject, string role) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), Tenant).Value;

    private static string Bank => Token("bank", LabRoles.Service);

    private static string CustomerToken(Guid customer) => Token(customer.ToString(), LabRoles.Customer);

    private static Func<HttpRequestMessage> Post(string url, string token, object? body, string key) => () =>
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", key);
        return request;
    };

    private static string Key() => Guid.NewGuid().ToString();

    private static async Task<T> Ok<T>(HttpClient client, Func<HttpRequestMessage> request)
    {
        var response = await client.SendAsync(request());
        ((int)response.StatusCode).ShouldBeInRange(200, 299, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static Task<WalletResponse> Fund(HttpClient client, Guid customer, long amount) =>
        Ok<WalletResponse>(client, Post("/wallets/fund", Bank, new FundWalletRequest(customer, Ccy, amount), Key()));

    private static async Task<Guid> Authorize(HttpClient client, Guid customer) =>
        (await Ok<CardPaymentResponse>(client, Post("/card-payments", CustomerToken(customer), new AuthorizeCardRequest(customer, Ccy, 40_00, "coffee"), Key()))).PaymentId;

    private static async Task<Guid> Open(HttpClient client, Guid customer) =>
        (await Ok<DepositResponse>(client, Post("/deposits", CustomerToken(customer), new OpenDepositRequest(customer, Ccy, 1_000_00, 30, 250, "acme"), Key()))).DepositId;

    private static async Task<Guid> Place(HttpClient client, Guid customer) =>
        (await Ok<FundHoldResponse>(client, Post("/fund-holds", CustomerToken(customer), new PlaceFundHoldRequest(customer, Ccy, 40_00, "hotel", 3600), Key()))).HoldId;

    /// <summary>Every Ledger route that moves money. Each one sets up what it needs on the first process and returns the request to repeat.</summary>
    private static readonly Dictionary<string, Func<HttpClient, Guid, StubBank, Task<Func<HttpRequestMessage>>>> Steps = new()
    {
        ["fundWallet"] = async (_, customer, _) =>
        {
            await Task.CompletedTask;
            return Post("/wallets/fund", Bank, new FundWalletRequest(customer, Ccy, 100_00), Key());
        },
        ["openDeposit"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 2_000_00);
            return Post("/deposits", CustomerToken(customer), new OpenDepositRequest(customer, Ccy, 1_000_00, 30, 250, "acme"), Key());
        },
        ["advanceDeposit"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 2_000_00);
            return Post($"/deposits/{await Open(client, customer)}/advance", CustomerToken(customer), null, Key());
        },
        ["redeemDeposit"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 2_000_00);
            return Post($"/deposits/{await Open(client, customer)}/redeem", CustomerToken(customer), null, Key());
        },
        ["authorizeCardPayment"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post("/card-payments", CustomerToken(customer), new AuthorizeCardRequest(customer, Ccy, 40_00, "coffee"), Key());
        },
        ["captureCardPayment"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post($"/card-payments/{await Authorize(client, customer)}/capture", Bank, new CaptureCardRequest(25_00), Key());
        },
        ["settleCardPayment"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            var id = await Authorize(client, customer);
            await Ok<CardPaymentResponse>(client, Post($"/card-payments/{id}/capture", Bank, new CaptureCardRequest(25_00), Key()));
            return Post($"/card-payments/{id}/settle", Bank, null, Key());
        },
        ["refundCardPayment"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            var id = await Authorize(client, customer);
            await Ok<CardPaymentResponse>(client, Post($"/card-payments/{id}/capture", Bank, new CaptureCardRequest(25_00), Key()));
            return Post($"/card-payments/{id}/refund", Bank, null, Key());
        },
        ["reverseCardPayment"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post($"/card-payments/{await Authorize(client, customer)}/reverse", CustomerToken(customer), null, Key());
        },
        ["requestPayout"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 500_00);
            return Post("/payouts", CustomerToken(customer), new RequestPayoutRequest(customer, Ccy, 200_00, "GB29NWBK60161331926819"), Key());
        },
        ["advancePayout"] = async (client, customer, bank) =>
        {
            await Fund(client, customer, 500_00);
            bank.Open = false;
            var payout = await Ok<PayoutResponse>(client, Post("/payouts", CustomerToken(customer), new RequestPayoutRequest(customer, Ccy, 200_00, "GB29NWBK60161331926819"), Key()));
            bank.Open = true;
            return Post($"/payouts/{payout.PayoutId}/advance", CustomerToken(customer), null, Key());
        },
        ["placeFundHold"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post("/fund-holds", CustomerToken(customer), new PlaceFundHoldRequest(customer, Ccy, 40_00, "hotel", 3600), Key());
        },
        ["captureFundHold"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post($"/fund-holds/{await Place(client, customer)}/capture", Bank, new CaptureFundHoldRequest(25_00), Key());
        },
        ["releaseFundHold"] = async (client, customer, _) =>
        {
            await Fund(client, customer, 100_00);
            return Post($"/fund-holds/{await Place(client, customer)}/release", CustomerToken(customer), null, Key());
        },
    };

    public static TheoryData<string> MoneySteps() => [.. Steps.Keys];

    private sealed record Answer(HttpStatusCode Status, string? Location, string? ContentType, byte[] Body, bool Replayed);

    private static async Task<Answer> Send(HttpClient client, Func<HttpRequestMessage> request)
    {
        var response = await client.SendAsync(request());
        return new Answer(
            response.StatusCode,
            response.Headers.Location?.ToString(),
            response.Content.Headers.ContentType?.ToString(),
            await response.Content.ReadAsByteArrayAsync(),
            response.Headers.TryGetValues("Idempotency-Replayed", out var values) && values.Contains("true"));
    }

    private static async Task<NpgsqlDataSource> Database()
    {
        var data = NpgsqlDataSource.Create(Postgres);
        await PostgresJournalStore.EnsureAsync(data, default);
        await PostgresLedgerIdempotencyStore.EnsureAsync(data, default);
        return data;
    }

    /// <summary>Every journal that touches one of the customer's accounts, by reference. A customer is new in every test, so nothing else is counted.</summary>
    private static async Task<List<string>> JournalsOf(NpgsqlDataSource data, Guid customer)
    {
        await using var command = data.CreateCommand(
            """
            SELECT j.reference FROM ledger_journals j
             WHERE j.tenant_id = @t AND EXISTS (SELECT 1 FROM ledger_postings p WHERE p.journal_id = j.id AND p.account LIKE '%' || @c || '%')
             ORDER BY j.seq
            """);
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("c", customer.ToString("N"));
        var references = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    private static async Task<long> CountOf(NpgsqlDataSource data, string reference)
    {
        await using var command = data.CreateCommand("SELECT count(*) FROM ledger_journals WHERE tenant_id = @t AND reference = @r");
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("r", reference);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed record KeyRow(string Status, string[] Journals, byte[]? Body);

    private static async Task<KeyRow?> KeyOf(NpgsqlDataSource data, string key)
    {
        await using var command = data.CreateCommand("SELECT status, journal_references, response_body FROM ledger_idempotency WHERE tenant_id = @t AND idem_key = @k");
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("k", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new KeyRow(reader.GetString(0), reader.GetFieldValue<string[]>(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2))
            : null;
    }

    private static string KeyIn(Func<HttpRequestMessage> request) => request().Headers.GetValues("Idempotency-Key").Single();

    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(MoneySteps))]
    public async Task A_money_step_repeated_on_a_new_process_gets_the_first_response_byte_for_byte_and_books_nothing_again(string step)
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        Func<HttpRequestMessage> request;
        Answer first;
        List<string> booked;
        List<string> byThisStep;
        await using (var before = Start(bank))
        {
            request = await Steps[step](before.Client, customer, bank);
            var journalsBefore = await JournalsOf(data, customer);
            first = await Send(before.Client, request);
            ((int)first.Status).ShouldBeInRange(200, 299, System.Text.Encoding.UTF8.GetString(first.Body));
            first.Replayed.ShouldBeFalse();
            booked = await JournalsOf(data, customer);
            byThisStep = [.. booked.Except(journalsBefore)];
        }

        await using var after = Start(bank);
        var retried = await Send(after.Client, request);

        retried.Status.ShouldBe(first.Status);
        retried.Location.ShouldBe(first.Location);
        retried.ContentType.ShouldBe(first.ContentType);
        retried.Body.ShouldBe(first.Body);
        retried.Replayed.ShouldBeTrue();
        (await JournalsOf(data, customer)).ShouldBe(booked);
        booked.ShouldBe(booked.Distinct());
        var row = (await KeyOf(data, KeyIn(request)))!;
        row.Status.ShouldBe("completed");
        row.Body.ShouldBe(first.Body);
        byThisStep.ShouldBeSubsetOf(row.Journals);
        foreach (var reference in row.Journals)
        {
            (await CountOf(data, reference)).ShouldBe(1);
        }
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task A_capture_replayed_after_the_payment_settled_still_answers_with_the_capture_and_a_changed_body_is_refused()
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        Func<HttpRequestMessage> capture;
        Answer first;
        Guid id;
        await using (var before = Start(bank))
        {
            await Fund(before.Client, customer, 100_00);
            id = await Authorize(before.Client, customer);
            var key = Key();
            capture = Post($"/card-payments/{id}/capture", Bank, new CaptureCardRequest(25_00), key);
            first = await Send(before.Client, capture);
            await Ok<CardPaymentResponse>(before.Client, Post($"/card-payments/{id}/settle", Bank, null, Key()));
            var changed = await before.Client.SendAsync(Post($"/card-payments/{id}/capture", Bank, new CaptureCardRequest(30_00), key)());
            changed.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }

        await using var after = Start(bank);
        var replayed = await Send(after.Client, capture);

        replayed.Body.ShouldBe(first.Body);
        System.Text.Json.JsonSerializer.Deserialize<CardPaymentResponse>(replayed.Body, System.Text.Json.JsonSerializerOptions.Web)!.Status.ShouldBe("Captured");
        (await Ok<CardPaymentResponse>(after.Client, () =>
        {
            var get = new HttpRequestMessage(HttpMethod.Get, $"/card-payments/{id}");
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CustomerToken(customer));
            return get;
        })).Status.ShouldBe("Settled");
    }

    [RequiresInfraTheory(2113, 5432)]
    [InlineData(KillPoint.BeforeTheJournalCommits)]
    [InlineData(KillPoint.AfterTheJournalCommits)]
    public async Task A_process_killed_between_the_reservation_and_the_response_leaves_key_and_journal_together_and_the_retry_completes_once(KillPoint point)
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        Guid id;
        await using (var setup = Start(bank))
        {
            await Fund(setup.Client, customer, 100_00);
            id = await Authorize(setup.Client, customer);
        }

        var booked = await JournalsOf(data, customer);
        var capture = Post($"/card-payments/{id}/capture", Bank, new CaptureCardRequest(25_00), Key());
        var key = KeyIn(capture);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var death = new CancellationTokenSource();
        var dying = Start(bank, services: s => s.Replace(ServiceDescriptor.Singleton<IJournalStore>(sp =>
            new DyingBook(new PostgresJournalStore(sp.GetRequiredService<NpgsqlDataSource>(), recordsIdempotency: true), point, reached, death.Token))));
        var lost = dying.Client.SendAsync(capture());
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var held = (await KeyOf(data, key))!;
        held.Status.ShouldBe("in_progress");
        held.Body.ShouldBeNull();
        var journalsAtDeath = await JournalsOf(data, customer);
        if (point == KillPoint.BeforeTheJournalCommits)
        {
            journalsAtDeath.ShouldBe(booked);
            held.Journals.ShouldBeEmpty();
        }
        else
        {
            var close = journalsAtDeath.Except(booked).ShouldHaveSingleItem();
            close.ShouldBe(Books.CardCloseReference(id));
            held.Journals.ShouldBe([close]);
        }

        var clock = new Clock();
        await using var restarted = Start(bank, clock);
        var whileHeld = await restarted.Client.SendAsync(capture());
        whileHeld.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await whileHeld.Content.ReadAsStringAsync()).ShouldContain("idempotency.in_progress");
        whileHeld.Headers.RetryAfter.ShouldNotBeNull();

        clock.Advance(LedgerIdempotencyOptions.Default.Lease + TimeSpan.FromSeconds(1));
        var completed = await Send(restarted.Client, capture);
        var replayed = await Send(restarted.Client, capture);

        completed.Status.ShouldBe(HttpStatusCode.OK);
        completed.Replayed.ShouldBeFalse();
        System.Text.Json.JsonSerializer.Deserialize<CardPaymentResponse>(completed.Body, System.Text.Json.JsonSerializerOptions.Web)!.Status.ShouldBe("Captured");
        replayed.Body.ShouldBe(completed.Body);
        replayed.Replayed.ShouldBeTrue();
        var journals = await JournalsOf(data, customer);
        journals.Except(booked).ShouldBe([Books.CardCloseReference(id)]);
        var row = (await KeyOf(data, key))!;
        row.Status.ShouldBe("completed");
        row.Journals.ShouldBe([Books.CardCloseReference(id)]);
        row.Body.ShouldBe(completed.Body);

        await death.CancelAsync();
        var lateAnswer = await lost.ContinueWith(t => t.IsCompletedSuccessfully ? (int?)t.Result.StatusCode : null, TaskScheduler.Default);
        lateAnswer.ShouldNotBe((int)HttpStatusCode.OK);
        await dying.DisposeAsync();
        (await KeyOf(data, key))!.Body.ShouldBe(completed.Body);
        (await JournalsOf(data, customer)).ShouldBe(journals);
    }

    private static string FundReference(string key) => $"fund:{Tenant}:{key}";

    private static Func<HttpRequestMessage> FundRequest(Guid customer, long amount, string key) =>
        Post("/wallets/fund", Bank, new FundWalletRequest(customer, Ccy, amount), key);

    private static async Task<long> BalanceOf(HttpClient client, Guid customer) =>
        (await Ok<WalletResponse>(client, () =>
        {
            var get = new HttpRequestMessage(HttpMethod.Get, $"/wallets/{customer}/{Ccy}");
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Bank);
            return get;
        })).BalanceMinor;

    private static WalletResponse WalletIn(Answer answer) =>
        System.Text.Json.JsonSerializer.Deserialize<WalletResponse>(answer.Body, System.Text.Json.JsonSerializerOptions.Web)!;

    [RequiresInfraFact(2113, 5432)]
    public async Task A_slow_request_that_is_still_alive_keeps_renewing_its_lease_so_a_retry_past_the_lease_gets_409_and_not_a_second_run()
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        var lease = TimeSpan.FromSeconds(3);
        var key = Key();
        var fund = FundRequest(customer, 100_00, key);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var slow = Start(bank, services: Slow(reached, go.Task), lease: lease);
        await using var other = Start(bank, lease: lease);

        var first = Send(slow.Client, fund);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(lease * 2);
        var retry = await other.Client.SendAsync(fund());
        go.SetResult();
        var answered = await first;

        retry.StatusCode.ShouldBe(HttpStatusCode.Conflict, await retry.Content.ReadAsStringAsync());
        (await retry.Content.ReadAsStringAsync()).ShouldContain("idempotency.in_progress");
        answered.Status.ShouldBe(HttpStatusCode.Created);
        answered.Replayed.ShouldBeFalse();
        var replayed = await Send(other.Client, fund);
        replayed.Body.ShouldBe(answered.Body);
        replayed.Replayed.ShouldBeTrue();
        (await CountOf(data, FundReference(key))).ShouldBe(1);
        (await BalanceOf(other.Client, customer)).ShouldBe(100_00);
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task A_request_overtaken_after_its_lease_that_resumes_normally_answers_with_the_stored_response_and_never_its_own()
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        var key = Key();
        var fund = FundRequest(customer, 100_00, key);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stalled = Start(bank, services: Slow(reached, go.Task));
        var ahead = new Clock();
        ahead.Advance(LedgerIdempotencyOptions.Default.Lease + TimeSpan.FromSeconds(5));
        await using var other = Start(bank, ahead);

        var zombie = Send(stalled.Client, fund);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var tookOver = await Send(other.Client, fund);
        tookOver.Status.ShouldBe(HttpStatusCode.Created, System.Text.Encoding.UTF8.GetString(tookOver.Body));
        WalletIn(tookOver).BalanceMinor.ShouldBe(100_00);
        await Ok<WalletResponse>(other.Client, FundRequest(customer, 50_00, Key()));
        go.SetResult();
        var resumed = await zombie;

        resumed.Status.ShouldBe(tookOver.Status);
        resumed.Location.ShouldBe(tookOver.Location);
        resumed.Body.ShouldBe(tookOver.Body);
        resumed.Replayed.ShouldBeTrue();
        (await KeyOf(data, key))!.Body.ShouldBe(tookOver.Body);
        (await CountOf(data, FundReference(key))).ShouldBe(1);
        (await BalanceOf(other.Client, customer)).ShouldBe(150_00);
    }

    public enum PastRetention { ExpiredBeforeTheSweep, Swept }

    [RequiresInfraTheory(2113, 5432)]
    [InlineData(PastRetention.ExpiredBeforeTheSweep, 100_00)]
    [InlineData(PastRetention.Swept, 100_00)]
    [InlineData(PastRetention.ExpiredBeforeTheSweep, 70_00)]
    [InlineData(PastRetention.Swept, 70_00)]
    public async Task A_key_past_its_retention_is_still_recognised_by_the_book_so_funding_again_never_credits_twice(PastRetention state, long amountOnRepeat)
    {
        await using var data = await Database();
        var customer = Guid.NewGuid();
        var bank = new StubBank();
        var key = Key();
        await using (var then = Start(bank))
        {
            (await Send(then.Client, FundRequest(customer, 100_00, key))).Status.ShouldBe(HttpStatusCode.Created);
        }

        if (state == PastRetention.Swept)
        {
            await using var sweep = data.CreateCommand("DELETE FROM ledger_idempotency WHERE tenant_id = @t AND idem_key = @k AND status = 'completed'");
            sweep.Parameters.AddWithValue("t", Tenant);
            sweep.Parameters.AddWithValue("k", key);
            (await sweep.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        var later = new Clock();
        later.Advance(LedgerIdempotencyOptions.Default.Retention + TimeSpan.FromDays(1));
        await using var now = Start(bank, later);
        var repeated = await Send(now.Client, FundRequest(customer, amountOnRepeat, key));

        if (amountOnRepeat == 100_00)
        {
            repeated.Status.ShouldBe(HttpStatusCode.Created, System.Text.Encoding.UTF8.GetString(repeated.Body));
            WalletIn(repeated).BalanceMinor.ShouldBe(100_00);
        }
        else
        {
            repeated.Status.ShouldBe(HttpStatusCode.Conflict);
            System.Text.Encoding.UTF8.GetString(repeated.Body).ShouldContain("ledger.reference_reused");
        }

        repeated.Replayed.ShouldBeFalse();
        (await CountOf(data, FundReference(key))).ShouldBe(1);
        (await BalanceOf(now.Client, customer)).ShouldBe(100_00);
        (await JournalsOf(data, customer)).ShouldBe([FundReference(key)]);
    }

    [RequiresInfraFact(5432)]
    public async Task The_sweep_deletes_only_completed_keys_past_their_retention_and_never_a_reservation_in_progress()
    {
        await using var data = await Database();
        var past = new Clock();
        past.Advance(-TimeSpan.FromDays(40));
        var then = new PostgresLedgerIdempotencyStore(data, past, LedgerIdempotencyOptions.Default);
        var now = new PostgresLedgerIdempotencyStore(data, TimeProvider.System, LedgerIdempotencyOptions.Default);
        var response = new StoredResponse(200, null, "application/json", "{}"u8.ToArray());
        IdempotencyOwner Owner(string name) => new(Tenant, "sweep-test", "captureCardPayment", $"{name}-{Guid.NewGuid()}");

        var expired = Owner("expired");
        var abandoned = Owner("abandoned");
        var fresh = Owner("fresh");
        var oldCompletion = await then.ReserveAsync(expired, "h", default);
        await then.CompleteAsync(expired, oldCompletion.Token, response, default);
        (await then.ReserveAsync(abandoned, "h", default)).State.ShouldBe(ReservationState.Started);
        var freshCompletion = await now.ReserveAsync(fresh, "h", default);
        await now.CompleteAsync(fresh, freshCompletion.Token, response, default);

        var sweeper = new LedgerIdempotencySweeper(
            now, LedgerIdempotencyOptions.Default with { SweepBatch = 1 }, TimeProvider.System,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LedgerIdempotencySweeper>.Instance);
        (await sweeper.SweepOnceAsync(default)).ShouldBeGreaterThanOrEqualTo(1);

        (await now.JournalsOfAsync(expired, default)).ShouldBeNull();
        (await now.JournalsOfAsync(abandoned, default)).ShouldNotBeNull();
        (await now.JournalsOfAsync(fresh, default)).ShouldNotBeNull();
        (await now.ReserveAsync(fresh, "h", default)).State.ShouldBe(ReservationState.Completed);
        (await now.ReserveAsync(fresh, "other", default)).State.ShouldBe(ReservationState.PayloadMismatch);
    }

    private static Journal FundJournal(Guid customer) =>
        Books.FundWallet($"fund:{Tenant}:{Guid.NewGuid()}", Tenant, customer, Ccy, 10_00, DateTimeOffset.UtcNow).Value;

    [RequiresInfraFact(5432)]
    public async Task A_journal_posted_under_a_reservation_another_request_took_over_is_rolled_back_and_the_holder_records_its_own()
    {
        await using var data = await Database();
        var stale = new Clock();
        stale.Advance(-TimeSpan.FromMinutes(5));
        var owner = new IdempotencyOwner(Tenant, "fence-test", "fundWallet", Guid.NewGuid().ToString());
        var store = new PostgresLedgerIdempotencyStore(data, TimeProvider.System, LedgerIdempotencyOptions.Default);
        var book = new PostgresJournalStore(data, recordsIdempotency: true);
        var first = await new PostgresLedgerIdempotencyStore(data, stale, LedgerIdempotencyOptions.Default).ReserveAsync(owner, "h", default);
        var second = await store.ReserveAsync(owner, "h", default);
        second.State.ShouldBe(ReservationState.Started);
        var journal = FundJournal(Guid.NewGuid());

        Lab.SharedKernel.Result<PostOutcome> late;
        using (LedgerIdempotencyContext.Enter(owner, first.Token))
        {
            late = await book.PostAsync(journal, default);
        }

        late.IsFailure.ShouldBeTrue();
        late.Error.Code.ShouldBe("idempotency.in_progress");
        (await book.ByReferenceAsync(Tenant, journal.Reference, default)).ShouldBeNull();
        (await store.JournalsOfAsync(owner, default)).ShouldBeEmpty();

        using (LedgerIdempotencyContext.Enter(owner, second.Token))
        {
            (await book.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Posted);
        }

        (await store.JournalsOfAsync(owner, default)).ShouldBe([journal.Reference]);
    }

    [RequiresInfraFact(5432)]
    public async Task A_failed_request_gives_back_a_key_that_moved_nothing_and_keeps_one_that_did_with_its_lease_ended()
    {
        await using var data = await Database();
        var store = new PostgresLedgerIdempotencyStore(data, TimeProvider.System, LedgerIdempotencyOptions.Default);
        var book = new PostgresJournalStore(data, recordsIdempotency: true);
        var idle = new IdempotencyOwner(Tenant, "release-test", "fundWallet", Guid.NewGuid().ToString());
        var moved = idle with { Key = Guid.NewGuid().ToString() };

        var nothing = await store.ReserveAsync(idle, "h", default);
        await store.ReleaseAsync(idle, nothing.Token, default);
        var something = await store.ReserveAsync(moved, "h", default);
        var journal = FundJournal(Guid.NewGuid());
        using (LedgerIdempotencyContext.Enter(moved, something.Token))
        {
            (await book.PostAsync(journal, default)).Value.ShouldBe(PostOutcome.Posted);
        }

        await store.ReleaseAsync(moved, something.Token, default);

        (await store.JournalsOfAsync(idle, default)).ShouldBeNull();
        (await store.JournalsOfAsync(moved, default)).ShouldBe([journal.Reference]);
        var retry = await store.ReserveAsync(moved, "h", default);
        retry.State.ShouldBe(ReservationState.Started);
        (await store.JournalsOfAsync(moved, default)).ShouldBe([journal.Reference]);
    }

    [RequiresInfraFact(5432)]
    public async Task A_completed_key_past_its_retention_answers_as_a_new_key_even_before_the_sweep_runs()
    {
        await using var data = await Database();
        var past = new Clock();
        past.Advance(-TimeSpan.FromDays(31));
        var then = new PostgresLedgerIdempotencyStore(data, past, LedgerIdempotencyOptions.Default);
        var now = new PostgresLedgerIdempotencyStore(data, TimeProvider.System, LedgerIdempotencyOptions.Default);
        var owner = new IdempotencyOwner(Tenant, "retention-test", "fundWallet", Guid.NewGuid().ToString());
        var old = await then.ReserveAsync(owner, "h", default);
        await then.CompleteAsync(owner, old.Token, new StoredResponse(201, "/wallets/x", "application/json", "{}"u8.ToArray()), default);

        (await then.ReserveAsync(owner, "h", default)).State.ShouldBe(ReservationState.Completed);
        (await now.ReserveAsync(owner, "other", default)).State.ShouldBe(ReservationState.Started);
    }
}

/// <summary>A theory that is skipped, not passed, unless every given localhost port accepts connections.</summary>
public sealed class RequiresInfraTheoryAttribute : TheoryAttribute
{
    public RequiresInfraTheoryAttribute(params int[] ports)
    {
        var closed = ports.FirstOrDefault(p => !RequiresInfraFactAttribute.IsReachable(p));
        if (closed != 0)
        {
            Skip = $"Infrastructure not running: localhost:{closed} refused the connection (run `make up-infra`).";
        }
    }
}
