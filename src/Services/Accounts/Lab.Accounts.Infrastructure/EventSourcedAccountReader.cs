using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Infrastructure;

internal sealed class EventSourcedAccountReader(IAggregateRepository<Account, Guid> repository) : IAccountReader
{
    public async Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
    {
        var account = await repository.LoadAsync(accountId, ct);
        return account is null
            ? null
            : new AccountView(account.Id, account.HolderId, account.Currency, account.Balance, account.Version);
    }
}
