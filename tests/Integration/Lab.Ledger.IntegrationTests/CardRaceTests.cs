using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Capture and reverse of one card payment racing from two processes against EventStoreDB and Postgres, while the same customer has a
/// second authorization sitting on the same hold account. Only one of them may move money, and the second authorization stays whole.
/// </summary>
public sealed class CardRaceRealInfraTests
{
    private const string Postgres = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const int Iterations = 300;

    private static async Task<ServiceProvider> StartAsync()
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
        services.AddSingleton(TimeProvider.System);
        services.AddLedgerApplication();
        services.AddLedgerInfrastructure(configuration);
        var sp = services.BuildServiceProvider();
        await PostgresJournalStore.EnsureAsync(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), default);
        return sp;
    }

    private static async Task<Result<TResult>> Send<TCommand, TResult>(ServiceProvider sp, TCommand command) where TCommand : ICommand<TResult>
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private static Task<long> Balance(ServiceProvider sp, string account) => sp.GetRequiredService<IJournalStore>().BalanceAsync(account, default);

    private static async Task<CardPayment> Load(ServiceProvider sp, Guid id)
    {
        await using var scope = sp.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAggregateRepository<CardPayment, Guid>>().LoadAsync(id, default))!;
    }

    private static async Task<IReadOnlyList<StoredEvent>> Stream(ServiceProvider sp, Guid id) =>
        await sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(LedgerServices.CardCategory, id), 0, default);

    [RequiresInfraFact(2113, 5432)]
    public async Task Capture_and_reverse_racing_against_the_real_stores_never_touch_the_other_authorization()
    {
        var merchant = "pump" + Guid.NewGuid().ToString("N")[..8];
        await using var setup = await StartAsync();
        await using var capturer = await StartAsync();
        await using var reverser = await StartAsync();
        var customers = new List<Guid>();
        var leaks = 0;
        var captureWins = 0;
        for (var i = 0; i < Iterations; i++)
        {
            var customer = Guid.NewGuid();
            customers.Add(customer);
            (await Send<FundWalletCommand, Unit>(setup, new FundWalletCommand("uk", customer, "GBP", 100_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
            var raced = (await Send<AuthorizeCardCommand, Guid>(setup, new AuthorizeCardCommand("uk", customer, "GBP", 40_00, merchant, Guid.NewGuid().ToString()))).Value;
            var other = (await Send<AuthorizeCardCommand, Guid>(setup, new AuthorizeCardCommand("uk", customer, "GBP", 40_00, merchant, Guid.NewGuid().ToString()))).Value;

            var capture = Task.Run(() => Send<CaptureCardCommand, Unit>(capturer, new CaptureCardCommand(raced, 30_00, Guid.NewGuid().ToString())));
            var reverse = Task.Run(() => Send<ReverseCardCommand, Unit>(reverser, new ReverseCardCommand(raced, Guid.NewGuid().ToString())));
            await Task.WhenAll(capture, reverse);
            var captured = await capture;
            var reversed = await reverse;

            var wallet = await Balance(setup, AccountCode.Wallet("uk", customer, "GBP"));
            var held = await Balance(setup, AccountCode.Hold("uk", customer, "GBP"));
            var payment = await Load(setup, raced);
            var expectedWallet = payment.Status == CardPaymentStatus.Captured ? 30_00 : 60_00;
            if (held != 40_00 || wallet != expectedWallet || (captured.IsSuccess && reversed.IsSuccess))
            {
                leaks++;
                continue;
            }

            if (captured.IsSuccess)
            {
                captureWins++;
                payment.Status.ShouldBe(CardPaymentStatus.Captured);
                payment.Captured.ShouldBe(30_00);
                (await Stream(setup, raced)).Select(e => e.Data.GetType()).ShouldBe([typeof(CardAuthorized), typeof(CardCaptured)]);
            }
            else
            {
                reversed.IsSuccess.ShouldBeTrue();
                payment.Status.ShouldBe(CardPaymentStatus.Reversed);
                (await Stream(setup, raced)).Select(e => e.Data.GetType()).ShouldBe([typeof(CardAuthorized), typeof(CardReversed)]);
            }

            (await Load(setup, other)).Status.ShouldBe(CardPaymentStatus.Authorized);
        }

        leaks.ShouldBe(0, $"{leaks} of {Iterations} races moved money that belonged to the other authorization");
        (await Balance(setup, AccountCode.Merchant("uk", merchant, "GBP"))).ShouldBe(captureWins * 30_00L);
        var recomputed = await new PostgresJournalStore(setup.GetRequiredService<Npgsql.NpgsqlDataSource>()).BalancesFromPostingsAsync("uk", default);
        foreach (var customer in customers)
        {
            recomputed[AccountCode.Wallet("uk", customer, "GBP")].ShouldBe(await Balance(setup, AccountCode.Wallet("uk", customer, "GBP")));
            recomputed[AccountCode.Hold("uk", customer, "GBP")].ShouldBe(40_00);
        }
    }
}
