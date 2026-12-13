using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public static class AccountErrors
{
    public static readonly Error InvalidAmount = Error.Validation("account.invalid_amount", "Amount must be greater than zero.");
    public static readonly Error InvalidCurrency = Error.Validation("account.invalid_currency", "Currency must be a supported 3 letter ISO 4217 code.");
    public static readonly Error InvalidId = Error.Validation("account.invalid_id", "Account and holder ids are required.");
    public static readonly Error InsufficientFunds = Error.BusinessRule("account.insufficient_funds", "Insufficient funds.");
    public static readonly Error CurrencyMismatch = Error.BusinessRule("account.currency_mismatch", "Source and destination accounts hold different currencies.");
    public static readonly Error InvalidShardCount = Error.Validation("account.invalid_shard_count", "A hot account has between 2 and 64 shards.");
    public static readonly Error NotHot = Error.BusinessRule("account.not_hot", "The account is not split into shards.");
    public static readonly Error ShardWentBackwards = Error.BusinessRule("account.shard_went_backwards", "A shard reported less money than was already swept from it.");
    public static readonly Error SameAccount = Error.BusinessRule("account.same_account", "Source and destination must differ.");
}
