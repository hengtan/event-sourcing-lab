using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public static class AccountErrors
{
    public static readonly Error InvalidAmount = Error.Validation("account.invalid_amount", "Amount must be greater than zero.");
    public static readonly Error InvalidCurrency = Error.Validation("account.invalid_currency", "Currency must be a 3 letter ISO code.");
    public static readonly Error InvalidId = Error.Validation("account.invalid_id", "Account and holder ids are required.");
    public static readonly Error InsufficientFunds = Error.BusinessRule("account.insufficient_funds", "Insufficient funds.");
    public static readonly Error SameAccount = Error.BusinessRule("account.same_account", "Source and destination must differ.");
}
