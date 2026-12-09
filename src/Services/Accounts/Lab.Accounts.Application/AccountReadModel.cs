namespace Lab.Accounts.Application;

public sealed record AccountView(Guid AccountId, Guid HolderId, string Currency, decimal Balance, long Version);

/// <summary>Port for reads. Event store backed today, MongoDB projection in phase 2, same contract.</summary>
public interface IAccountReader
{
    Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct);
}
