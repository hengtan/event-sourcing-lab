using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Tests;

public sealed class JournalTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static (List<JournalEntry> Journal, AccountReadModel Model) Run(Guid id, params IDomainEvent[] events)
    {
        var journal = new List<JournalEntry>();
        AccountReadModel? model = null;
        for (var i = 0; i < events.Length; i++)
        {
            var e = new SubscribedEvent(i, StreamId.For("account", id), i, events[i], EventMetadata.Empty);
            model = AccountProjector.Apply(model, e);
            if (JournalProjector.TryEntry(e, out var entry))
            {
                journal.Add(entry);
            }
        }

        return (journal, model!);
    }

    private static AccountOpened Opened(Guid id) => new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL");

    [Fact]
    public void Every_entry_balances_on_its_own_whatever_the_event()
    {
        var id = Guid.NewGuid();
        var (journal, _) = Run(
            id, Opened(id),
            new MoneyDeposited(Guid.NewGuid(), T0, 50_000, "BRL", null),
            new MoneyWithdrawn(Guid.NewGuid(), T0, 12_000, "BRL", null),
            new CardPurchaseAuthorized(Guid.NewGuid(), T0, 8000, "BRL", "Padaria", null),
            new MoneyTransferred(Guid.NewGuid(), T0, 5000, "BRL", Guid.NewGuid(), "t:debit"));

        journal.Count.ShouldBe(4);
        journal.ShouldAllBe(e => e.Postings.Sum(p => p.Debit) == e.Postings.Sum(p => p.Credit));
    }

    [Fact]
    public void Opening_an_account_posts_nothing()
    {
        var id = Guid.NewGuid();
        Run(id, Opened(id)).Journal.ShouldBeEmpty();
    }

    [Fact]
    public void A_transfer_credit_or_refund_comes_from_clearing_and_a_plain_deposit_from_cash()
    {
        var id = Guid.NewGuid();
        var (journal, _) = Run(
            id, Opened(id),
            new MoneyDeposited(Guid.NewGuid(), T0, 1000, "BRL", null),
            new MoneyDeposited(Guid.NewGuid(), T0, 2000, "BRL", "k:credit"),
            new MoneyDeposited(Guid.NewGuid(), T0, 3000, "BRL", "k:refund"));

        journal.Select(e => e.Postings.Single(p => p.Debit > 0).Ledger)
            .ShouldBe([Chart.Cash, Chart.TransferClearing, Chart.TransferClearing]);
    }

    [Fact]
    public void The_customer_balance_in_the_journal_matches_the_aggregate_and_nothing_diverges()
    {
        var id = Guid.NewGuid();
        var (journal, model) = Run(
            id, Opened(id),
            new MoneyDeposited(Guid.NewGuid(), T0, 100_000, "BRL", null),
            new MoneyWithdrawn(Guid.NewGuid(), T0, 30_000, "BRL", null),
            new CardPurchaseAuthorized(Guid.NewGuid(), T0, 10_000, "BRL", "Padaria", null));

        var report = Reconciler.Run(journal, [model], T0);

        report.Healthy.ShouldBeTrue();
        report.Balanced.ShouldBeTrue();
        report.Divergences.ShouldBeEmpty();
        model.Balance.ShouldBe(600m);
        report.Entries.ShouldBe(3);
    }

    [Fact]
    public void A_tampered_journal_entry_is_reported_as_a_divergence_with_both_figures()
    {
        var id = Guid.NewGuid();
        var (journal, model) = Run(id, Opened(id), new MoneyDeposited(Guid.NewGuid(), T0, 100_000, "BRL", null), new MoneyWithdrawn(Guid.NewGuid(), T0, 30_000, "BRL", null));
        var forged = journal[1] with { Postings = [new Posting(Chart.CustomerDeposits, id, 250m, 0m), new Posting(Chart.Cash, null, 0m, 250m)] };

        var report = Reconciler.Run([journal[0], forged], [model], T0);

        report.Healthy.ShouldBeFalse();
        var divergence = report.Divergences.ShouldHaveSingleItem();
        divergence.AccountId.ShouldBe(id);
        divergence.Journal.ShouldBe(750m);
        divergence.ReadModel.ShouldBe(700m);
    }

    [Fact]
    public void An_unbalanced_entry_makes_the_trial_balance_fail()
    {
        var id = Guid.NewGuid();
        var (journal, model) = Run(id, Opened(id), new MoneyDeposited(Guid.NewGuid(), T0, 10_000, "BRL", null));
        var broken = journal[0] with { Postings = [new Posting(Chart.Cash, null, 100m, 0m), new Posting(Chart.CustomerDeposits, id, 0m, 90m)] };

        var report = Reconciler.Run([broken], [model], T0);

        report.Balanced.ShouldBeFalse();
        report.Healthy.ShouldBeFalse();
    }

    [Fact]
    public void An_account_whose_journal_has_not_caught_up_is_lagging_not_divergent()
    {
        var id = Guid.NewGuid();
        var (journal, model) = Run(id, Opened(id), new MoneyDeposited(Guid.NewGuid(), T0, 10_000, "BRL", null), new MoneyDeposited(Guid.NewGuid(), T0, 5000, "BRL", null));

        var report = Reconciler.Run([journal[0]], [model], T0);

        report.Lagging.ShouldBe(1);
        report.Divergences.ShouldBeEmpty();
    }

    [Fact]
    public void Money_between_the_debit_and_the_credit_of_a_transfer_shows_as_in_transit_and_clears_when_it_lands()
    {
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        var (a, modelA) = Run(from, Opened(from), new MoneyDeposited(Guid.NewGuid(), T0, 20_000, "BRL", null), new MoneyTransferred(Guid.NewGuid(), T0, 8000, "BRL", to, "t:debit"));
        var (b, modelB) = Run(to, Opened(to));

        Reconciler.Run(a, [modelA, modelB], T0).InTransit.ShouldBe(80m);

        var (landed, modelB2) = Run(to, Opened(to), new MoneyDeposited(Guid.NewGuid(), T0, 8000, "BRL", "t:credit"));
        var report = Reconciler.Run([.. a, .. landed], [modelA, modelB2], T0);
        report.InTransit.ShouldBe(0m);
        report.Healthy.ShouldBeTrue();
        b.ShouldBeEmpty();
    }
}
