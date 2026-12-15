using Lab.Movements.Domain;

namespace Lab.Movements.Tests;

public sealed class MovementsStoreTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 13, 0, 0, TimeSpan.Zero);

    private static MovementsStore Seeded()
    {
        var store = new MovementsStore();
        store.Upsert(
            [new Account("acme", "42", "ANA"), new Account("acme", "43", "BRUNO"), new Account("globex", "42", "CARLA")],
            [new Movement(1, "acme", "42", At, 10_000, "DEPOSITO", null), new Movement(2, "globex", "42", At, 99_000, "DEPOSITO", null)],
            [new Transfer("TR00000007", "acme", "43", "42", 1, At, "old")]);
        return store;
    }

    [Fact]
    public void Importing_the_same_rows_twice_changes_nothing()
    {
        var store = Seeded();
        store.Upsert([new Account("acme", "42", "ANA")], [new Movement(1, "acme", "42", At, 10_000, "DEPOSITO", null)], []);

        store.Movements("acme", "42").Count.ShouldBe(1);
        MovementsStore.Balance(store.Movements("acme", "42")).ShouldBe(10_000);
    }

    [Fact]
    public void Reads_are_scoped_by_tenant_even_for_the_same_account_number()
    {
        var store = Seeded();
        MovementsStore.Balance(store.Movements("acme", "42")).ShouldBe(10_000);
        MovementsStore.Balance(store.Movements("globex", "42")).ShouldBe(99_000);
        store.HasAccount("globex", "43").ShouldBeFalse();
    }

    [Fact]
    public void A_local_transfer_continues_the_imported_id_ranges_and_balances_to_zero()
    {
        var store = Seeded();
        var result = store.Transfer("acme", "42", "43", 2_500, "ALUGUEL", "k1", At);

        result.Outcome.ShouldBe(TransferOutcome.Created);
        result.Transfer!.TransferId.ShouldBe("TR00000008");
        var legs = store.Movements("acme", "42").Concat(store.Movements("acme", "43")).Where(m => m.TransferId == "TR00000008").ToList();
        legs.Select(m => m.Sequence).Order().ShouldBe([3L, 4L]);
        legs.Sum(m => m.AmountMinor).ShouldBe(0);
    }

    [Fact]
    public void A_local_transfer_is_idempotent_per_tenant_and_refuses_a_reused_key()
    {
        var store = Seeded();
        var first = store.Transfer("acme", "42", "43", 100, "X", "k1", At);
        store.Transfer("acme", "42", "43", 100, "X", "k1", At).ShouldBe(new TransferResult(TransferOutcome.Replayed, first.Transfer));
        store.Transfer("acme", "42", "43", 200, "X", "k1", At).Outcome.ShouldBe(TransferOutcome.KeyReused);
        MovementsStore.Balance(store.Movements("acme", "42")).ShouldBe(9_900);
    }

    [Fact]
    public void A_local_transfer_refuses_overdraft_and_unknown_accounts()
    {
        var store = Seeded();
        store.Transfer("acme", "42", "43", 10_001, "X", "k1", At).Outcome.ShouldBe(TransferOutcome.InsufficientFunds);
        store.Transfer("acme", "42", "99", 1, "X", "k2", At).Outcome.ShouldBe(TransferOutcome.AccountMissing);
        store.Transfer("globex", "42", "43", 1, "X", "k3", At).Outcome.ShouldBe(TransferOutcome.AccountMissing);
    }
}
