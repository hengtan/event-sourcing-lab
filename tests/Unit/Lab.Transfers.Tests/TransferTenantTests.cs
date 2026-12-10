using Lab.Sagas;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Tests;

public sealed class TransferTenantTests
{
    private sealed class SpyAccounts : IAccountsGateway
    {
        public List<(string Call, string? Tenant)> Seen { get; } = [];

        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct)
        {
            Seen.Add(("debit", TenantContext.Current));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            Seen.Add((reference.EndsWith(":refund", StringComparison.Ordinal) ? "refund" : "credit", TenantContext.Current));
            return Task.FromResult(Result.Success());
        }
    }

    private static readonly TransferContext Context = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 10m, "uk");
    private static readonly SagaStepContext Step = new(Guid.NewGuid(), "step", 1);

    [Fact]
    public async Task Every_money_step_calls_accounts_inside_the_tenant_of_the_transfer()
    {
        var accounts = new SpyAccounts();

        await new DebitSourceStep(accounts).ExecuteAsync(Context, Step, CancellationToken.None);
        await new CreditDestinationStep(accounts).ExecuteAsync(Context, Step, CancellationToken.None);
        await new DebitSourceStep(accounts).CompensateAsync(Context, Step, CancellationToken.None);

        accounts.Seen.ShouldBe([("debit", "uk"), ("credit", "uk"), ("refund", "uk")]);
    }

    [Fact]
    public async Task The_tenant_scope_ends_with_the_step_so_it_never_leaks_into_the_next_unit_of_work()
    {
        await new DebitSourceStep(new SpyAccounts()).ExecuteAsync(Context, Step, CancellationToken.None);

        TenantContext.Current.ShouldBeNull();
    }

    [Fact]
    public void A_transfer_started_without_a_tenant_runs_in_the_default_one()
    {
        new TransferContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1m).TenantId.ShouldBe("default");
    }
}
