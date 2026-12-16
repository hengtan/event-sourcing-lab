using System.Diagnostics;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

/// <summary>
/// The merchant is the free text of the card authorization and of the fund hold. A card number or track data there is rejected before an
/// aggregate, a journal or a span exists, so it never reaches the event store or the book (docs/ESCOPO-PCI.md).
/// </summary>
public sealed class PciScopeTests : IDisposable
{
    private const string Pan = "4111111111111111";
    private static readonly DateTimeOffset T0 = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private readonly List<string> _tags = [];
    private readonly ActivityListener _listener;

    public PciScopeTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                lock (_tags)
                {
                    _tags.AddRange(a.TagObjects.Select(t => $"{t.Key}={t.Value}"));
                    _tags.Add(a.DisplayName);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    [Theory]
    [InlineData($"coffee {Pan}")]
    [InlineData("5555 5555 5555 4444")]
    [InlineData(";4111111111111111=25121010000000000000?")]
    public async Task A_card_authorization_with_card_data_in_the_merchant_is_rejected_and_moves_nothing(string merchant)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var key = Guid.NewGuid().ToString();

        var result = await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, merchant, key));

        result.Error.Code.ShouldBe("card.data_rejected");
        (await h.Wallet(customer)).ShouldBe(100_00);
        (await h.Sp.GetRequiredService<IAggregateRepository<CardPayment, Guid>>()
            .LoadAsync(DerivedId.For("card-payment", Harness.Tenant, key), default)).ShouldBeNull();
        (await h.Balanced()).ShouldBeTrue();
        lock (_tags)
        {
            _tags.ShouldAllBe(tag => !CardData.Contains(tag));
        }
    }

    [Fact]
    public async Task A_fund_hold_with_a_card_number_in_the_merchant_is_rejected_and_holds_nothing()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        var result = await h.Send<PlaceFundHoldCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, $"hotel {Pan}", 600, "hold-1"));

        result.Error.Code.ShouldBe("card.data_rejected");
        (await h.Wallet(customer)).ShouldBe(100_00);
        (await h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(0);
    }

    [Fact]
    public void The_domain_rejects_card_data_in_the_merchant_of_both_aggregates()
    {
        CardPayment.Authorize(Guid.NewGuid(), Guid.NewGuid(), "uk", "GBP", 10_00, $"coffee {Pan}", T0).Error.Code.ShouldBe("card.data_rejected");
        FundHold.Place(Guid.NewGuid(), Guid.NewGuid(), "uk", Money.Of(10_00, Currency.GBP), $"hotel {Pan}", T0.AddMinutes(10), T0)
            .Error.Code.ShouldBe("card.data_rejected");
    }

    [Fact]
    public async Task An_ordinary_merchant_still_authorizes()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee 24h", Guid.NewGuid().ToString())))
            .IsSuccess.ShouldBeTrue();
    }
}
