using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Application;
using Lab.Auth;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

public sealed class FundHoldApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('h', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public FundHoldApiTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b.UseSetting("Auth:SigningKey", Settings.SigningKey).UseSetting("Holds:ExpiryWorker", "false"));

    private static string Token(string subject, string role) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), "uk").Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    private static string Key() => Guid.NewGuid().ToString();

    [Fact]
    public async Task A_hold_is_placed_partly_captured_by_the_bank_and_the_rest_is_back_in_the_wallet()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        var bank = Token("bank", LabRoles.Service);
        (await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", bank, new FundWalletRequest(customer, "GBP", 100_00), Key()))).StatusCode.ShouldBe(HttpStatusCode.Created);

        var place = await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, new PlaceFundHoldRequest(customer, "GBP", 80_00, "hotel", 3600), Key()));
        place.StatusCode.ShouldBe(HttpStatusCode.Created);
        var hold = (await place.Content.ReadFromJsonAsync<FundHoldResponse>())!;
        hold.Status.ShouldBe("Active");
        (hold.ExpiresAt - hold.PlacedAt).ShouldBe(TimeSpan.FromHours(1));

        (await client.SendAsync(Req(HttpMethod.Post, $"/fund-holds/{hold.HoldId}/capture", token, new CaptureFundHoldRequest(55_00), Key()))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var capture = await client.SendAsync(Req(HttpMethod.Post, $"/fund-holds/{hold.HoldId}/capture", bank, new CaptureFundHoldRequest(55_00), Key()));

        capture.StatusCode.ShouldBe(HttpStatusCode.OK);
        var captured = (await capture.Content.ReadFromJsonAsync<FundHoldResponse>())!;
        captured.Status.ShouldBe("Captured");
        captured.CapturedMinor.ShouldBe(55_00);
        captured.ReleasedMinor.ShouldBe(25_00);
        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", token))).Content.ReadFromJsonAsync<WalletResponse>())!;
        wallet.BalanceMinor.ShouldBe(45_00);
        wallet.HeldMinor.ShouldBe(0);
    }

    [Fact]
    public async Task Writes_need_an_idempotency_key_and_a_repeat_returns_the_first_answer()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        (await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service), new FundWalletRequest(customer, "GBP", 100_00), Key()))).StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = new PlaceFundHoldRequest(customer, "GBP", 30_00, "hotel", 600);
        var key = Key();

        (await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, body))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var first = await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, body, key));
        var again = await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, body, key));
        var release = Key();
        var released = await client.SendAsync(Req(HttpMethod.Post, $"/fund-holds/{(await first.Content.ReadFromJsonAsync<FundHoldResponse>())!.HoldId}/release", token, null, release));

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        again.Headers.GetValues(IdempotencyScope.ReplayedHeader).ShouldContain("true");
        released.StatusCode.ShouldBe(HttpStatusCode.OK);
        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", token))).Content.ReadFromJsonAsync<WalletResponse>())!;
        wallet.BalanceMinor.ShouldBe(100_00);
    }

    [Fact]
    public async Task A_hold_beyond_the_available_balance_is_422_and_an_invalid_expiry_is_400()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        (await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service), new FundWalletRequest(customer, "GBP", 10_00), Key()))).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, new PlaceFundHoldRequest(customer, "GBP", 10_01, "hotel", 600), Key())))
            .StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await client.SendAsync(Req(HttpMethod.Post, "/fund-holds", token, new PlaceFundHoldRequest(customer, "GBP", 5_00, "hotel", 0), Key())))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}

/// <summary>
/// Holds against the real stores: EventStoreDB for the hold streams, Postgres for the book and the due schedule. Each "process" is a fresh
/// service provider with its own clock and nothing shared in memory, which is what a restart or a second replica looks like to this code.
/// </summary>
public sealed class FundHoldRealInfraTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const int TenMinutes = 600;

    /// <summary>
    /// When the holds of a test that runs the expiry pass are placed: far enough back that they come due at the real time. The pass claims
    /// every open hold that is due on its clock, in every tenant, and these tests share one Postgres with the other suites, so a pass on a
    /// clock ahead of the real time would also expire a ten-minute hold another test has just placed and still needs.
    /// </summary>
    private static DateTimeOffset PlacedSoTheHoldsAreDueNow() => DateTimeOffset.UtcNow.AddSeconds(-(TenMinutes + 1));

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ServiceProvider Process(DateTimeOffset now)
    {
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
        return services.BuildServiceProvider();
    }

    private static async Task<ServiceProvider> StartAsync(DateTimeOffset now)
    {
        var sp = Process(now);
        var data = sp.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await PostgresJournalStore.EnsureAsync(data, default);
        await PostgresFundHoldSchedule.EnsureAsync(data, default);
        return sp;
    }

    private static async Task<Result<TResult>> Send<TCommand, TResult>(ServiceProvider sp, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private static async Task Fund(ServiceProvider sp, Guid customer, long amount) =>
        (await Send<FundWalletCommand, Unit>(sp, new FundWalletCommand("uk", customer, "GBP", amount, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

    private static Task<long> Balance(ServiceProvider sp, string account) => sp.GetRequiredService<IJournalStore>().BalanceAsync(account, default);

    private static Task<long> Wallet(ServiceProvider sp, Guid customer) => Balance(sp, AccountCode.Wallet("uk", customer, "GBP"));

    private static Task<long> Held(ServiceProvider sp, Guid customer) => Balance(sp, AccountCode.Hold("uk", customer, "GBP"));

    private static async Task<FundHold?> Load(ServiceProvider sp, Guid id)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAggregateRepository<FundHold, Guid>>().LoadAsync(id, default);
    }

    private static async Task<IReadOnlyList<StoredEvent>> Stream(ServiceProvider sp, Guid id) =>
        await sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(LedgerServices.FundHoldCategory, id), 0, default);

    private static async Task RunWorkerUntilClosedAsync(ServiceProvider sp, Guid id)
    {
        for (var pass = 0; pass < 50 && (await Load(sp, id))?.Status is null or FundHoldStatus.Active; pass++)
        {
            await using var scope = sp.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default);
        }
    }

    private static PlaceFundHoldCommand Place(Guid customer, long amount, string merchant = "hotel") =>
        new("uk", customer, "GBP", amount, merchant, TenMinutes, Guid.NewGuid().ToString());

    [RequiresInfraFact(2113, 5432)]
    public async Task A_hold_expires_after_the_process_that_placed_it_is_gone_and_its_stream_replays()
    {
        var start = PlacedSoTheHoldsAreDueNow();
        var customer = Guid.NewGuid();
        Guid id;
        await using (var placing = await StartAsync(start))
        {
            await Fund(placing, customer, 100_00);
            id = (await Send<PlaceFundHoldCommand, Guid>(placing, Place(customer, 40_00))).Value;
            (await Wallet(placing, customer)).ShouldBe(60_00);
        }

        await using var restarted = await StartAsync(start.AddSeconds(TenMinutes + 1));
        await RunWorkerUntilClosedAsync(restarted, id);

        var hold = (await Load(restarted, id))!;
        hold.Status.ShouldBe(FundHoldStatus.Expired);
        hold.Released.ShouldBe(40_00);
        hold.Version.ShouldBe(1);
        (await Wallet(restarted, customer)).ShouldBe(100_00);
        (await Held(restarted, customer)).ShouldBe(0);
        (await Stream(restarted, id)).Select(e => e.Data.GetType()).ShouldBe([typeof(FundHoldPlaced), typeof(FundHoldExpired)]);
        (await restarted.GetRequiredService<PostgresFundHoldSchedule>().OutcomeOfAsync(id, default)).ShouldBe(FundHoldOutcomes.Expired);

        await RunWorkerUntilClosedAsync(restarted, id);
        await using (var scope = restarted.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().ProcessAsync(
                new FundHoldDue(id, "uk", customer, "GBP", 40_00, "hotel", start, start.AddSeconds(TenMinutes)), default);
        }

        (await Stream(restarted, id)).Count.ShouldBe(2);
        (await Wallet(restarted, customer)).ShouldBe(100_00);
        (await Send<CaptureFundHoldCommand, Unit>(restarted, new CaptureFundHoldCommand(id, 10_00, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("fund_hold.expired");
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task The_expiry_pass_of_these_tests_leaves_a_hold_that_was_just_placed_with_the_same_life_alone()
    {
        var start = PlacedSoTheHoldsAreDueNow();
        var due = Guid.NewGuid();
        var bystander = Guid.NewGuid();
        Guid dueHold;
        Guid freshHold;
        await using (var placing = await StartAsync(start))
        {
            await Fund(placing, due, 100_00);
            dueHold = (await Send<PlaceFundHoldCommand, Guid>(placing, Place(due, 40_00))).Value;
        }

        await using (var elsewhere = await StartAsync(DateTimeOffset.UtcNow))
        {
            await Fund(elsewhere, bystander, 100_00);
            freshHold = (await Send<PlaceFundHoldCommand, Guid>(elsewhere, Place(bystander, 40_00))).Value;
        }

        await using var sweeping = await StartAsync(start.AddSeconds(TenMinutes + 1));
        await RunWorkerUntilClosedAsync(sweeping, dueHold);
        await using (var scope = sweeping.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default);
        }

        (await Load(sweeping, dueHold))!.Status.ShouldBe(FundHoldStatus.Expired);
        (await Load(sweeping, freshHold))!.Status.ShouldBe(FundHoldStatus.Active, "the pass ran ahead of the real time and expired a hold that is not due");
        (await Held(sweeping, bystander)).ShouldBe(40_00);
        (await Stream(sweeping, freshHold)).Select(e => e.Data.GetType()).ShouldBe([typeof(FundHoldPlaced)]);
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task Two_replicas_expiring_at_once_close_each_hold_exactly_once()
    {
        var start = PlacedSoTheHoldsAreDueNow();
        var customer = Guid.NewGuid();
        var ids = new List<Guid>();
        await using (var placing = await StartAsync(start))
        {
            await Fund(placing, customer, 200_00);
            for (var i = 0; i < 20; i++)
            {
                ids.Add((await Send<PlaceFundHoldCommand, Guid>(placing, Place(customer, 10_00))).Value);
            }
        }

        await using var a = await StartAsync(start.AddSeconds(TenMinutes + 1));
        await using var b = await StartAsync(start.AddSeconds(TenMinutes + 1));
        for (var pass = 0; pass < 20 && (await Held(a, customer)) > 0; pass++)
        {
            await Task.WhenAll(Pass(a), Pass(b));
        }

        (await Wallet(a, customer)).ShouldBe(200_00);
        (await Held(a, customer)).ShouldBe(0);
        foreach (var id in ids)
        {
            (await Stream(a, id)).Select(e => e.Data.GetType()).ShouldBe([typeof(FundHoldPlaced), typeof(FundHoldExpired)]);
        }

        static async Task Pass(ServiceProvider sp)
        {
            await using var scope = sp.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default);
        }
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task Capture_and_expiry_racing_against_the_real_stores_have_exactly_one_winner()
    {
        const int Iterations = 40;
        var start = DateTimeOffset.UtcNow;
        var merchant = "inn" + Guid.NewGuid().ToString("N")[..8];
        await using var beforeExpiry = await StartAsync(start.AddSeconds(TenMinutes - 1));
        await using var afterExpiry = await StartAsync(start.AddSeconds(TenMinutes + 1));
        await using var placing = await StartAsync(start);
        var captureWins = 0;
        for (var i = 0; i < Iterations; i++)
        {
            var customer = Guid.NewGuid();
            await Fund(placing, customer, 100_00);
            var id = (await Send<PlaceFundHoldCommand, Guid>(placing, Place(customer, 40_00, merchant))).Value;
            var due = new FundHoldDue(id, "uk", customer, "GBP", 40_00, merchant, start, start.AddSeconds(TenMinutes));

            var capture = Task.Run(() => Send<CaptureFundHoldCommand, Unit>(beforeExpiry, new CaptureFundHoldCommand(id, 30_00, Guid.NewGuid().ToString())));
            var expiry = Task.Run(async () =>
            {
                await using var scope = afterExpiry.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().ProcessAsync(due, default);
            });
            await Task.WhenAll(capture, expiry);
            var captured = await capture;

            var hold = (await Load(placing, id))!;
            (await Held(placing, customer)).ShouldBe(0);
            (await Stream(placing, id)).Count.ShouldBe(2);
            if (captured.IsSuccess)
            {
                captureWins++;
                hold.Status.ShouldBe(FundHoldStatus.Captured);
                (await Wallet(placing, customer)).ShouldBe(70_00);
            }
            else
            {
                captured.Error.Code.ShouldBeOneOf("fund_hold.expired", "fund_hold.already_closed", "fund_hold.wrong_state");
                hold.Status.ShouldBe(FundHoldStatus.Expired);
                (await Wallet(placing, customer)).ShouldBe(100_00);
            }
        }

        (await Balance(placing, AccountCode.Merchant("uk", merchant, "GBP"))).ShouldBe(captureWins * 30_00L);
    }

    [RequiresInfraFact(2113, 5432)]
    public async Task A_partial_capture_against_the_real_stores_releases_the_rest_and_the_book_recomputes_the_same()
    {
        var start = DateTimeOffset.UtcNow;
        var customer = Guid.NewGuid();
        var merchant = "inn" + Guid.NewGuid().ToString("N")[..8];
        await using var sp = await StartAsync(start);
        await Fund(sp, customer, 100_00);
        var id = (await Send<PlaceFundHoldCommand, Guid>(sp, Place(customer, 80_00, merchant))).Value;

        (await Send<CaptureFundHoldCommand, Unit>(sp, new CaptureFundHoldCommand(id, 55_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await Wallet(sp, customer)).ShouldBe(45_00);
        (await Held(sp, customer)).ShouldBe(0);
        (await Balance(sp, AccountCode.Merchant("uk", merchant, "GBP"))).ShouldBe(55_00);
        (await Stream(sp, id)).Select(e => e.Data.GetType()).ShouldBe([typeof(FundHoldPlaced), typeof(FundHoldCaptured)]);
        var recomputed = await new PostgresJournalStore(sp.GetRequiredService<Npgsql.NpgsqlDataSource>()).BalancesFromPostingsAsync("uk", default);
        recomputed[AccountCode.Wallet("uk", customer, "GBP")].ShouldBe(45_00);
        recomputed[AccountCode.Hold("uk", customer, "GBP")].ShouldBe(0);
        (await sp.GetRequiredService<PostgresFundHoldSchedule>().OutcomeOfAsync(id, default)).ShouldBe(FundHoldOutcomes.Captured);
    }
}
