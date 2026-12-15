using Lab.Projections;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

/// <summary>
/// What the autocomplete asks the store for. <see cref="Prefix"/> is already folded. <see cref="Fuzzy"/> lets trigram similarity fill the
/// list after the prefix matches, and <see cref="Budget"/> is the most time the database may spend before the query is cancelled.
/// </summary>
public sealed record MerchantSuggestionQuery(string TenantId, Guid AccountId, string Prefix, bool Fuzzy, int Take, TimeSpan Budget);

/// <summary>One distinct merchant of the account. Match is prefix when the name or one of its words starts with what was typed, fuzzy otherwise.</summary>
public sealed record MerchantSuggestion(string Merchant, string Match, double Score, long Uses, DateTimeOffset LastSeenAt);

/// <summary>TimedOut is true when the store gave up at the budget, which is not the same as finding nothing.</summary>
public sealed record MerchantSuggestions(IReadOnlyList<MerchantSuggestion> Items, bool TimedOut)
{
    public static MerchantSuggestions Empty { get; } = new([], false);
}

public static class MerchantSuggestionMatches
{
    public const string Prefix = "prefix";
    public const string Fuzzy = "fuzzy";
}

public sealed record MerchantAutocompleteOptions(TimeSpan Budget)
{
    public static MerchantAutocompleteOptions Default { get; } = new(TimeSpan.FromMilliseconds(200));
}

/// <summary>
/// Merchant autocomplete over the distinct merchants of one account. Prefix matches always come first; from three characters on, trigram
/// similarity fills the rest of the list, so "padr" or "padria" still suggests "Padaria Estrela". The database gets a hard time budget,
/// and running out of it answers 503 instead of an empty list that would look like "no such merchant".
/// </summary>
public sealed class MerchantAutocomplete(IStatementSearchStore store, MerchantAutocompleteOptions options)
{
    public const int MaxPrefixLength = 50;
    public const int MinFuzzyLength = 3;
    public const int DefaultLimit = 8;
    public const int MaxLimit = 10;

    public static readonly Error InvalidPrefix = Error.Validation("search.invalid_prefix", $"prefix must have between 1 and {MaxPrefixLength} characters.");

    public static readonly Error InvalidLimit = Error.Validation("search.invalid_limit", $"limit must be between 1 and {MaxLimit}.");

    public static readonly Error TimedOut = Error.Unavailable("search.suggest_timeout", "Merchant suggestions took longer than their time budget.");

    public static Result<(string Prefix, int Limit)> Validate(string? prefix, int? limit)
    {
        var folded = SearchText.Fold(prefix ?? string.Empty);
        if (folded.Length is 0 || (prefix ?? string.Empty).Trim().Length > MaxPrefixLength)
        {
            return InvalidPrefix;
        }

        var take = limit ?? DefaultLimit;
        return take is < 1 or > MaxLimit ? InvalidLimit : (folded, take);
    }

    public async Task<Result<IReadOnlyList<MerchantSuggestion>>> SuggestAsync(string tenantId, Guid accountId, string? prefix, int? limit, CancellationToken ct)
    {
        if (!store.Searchable)
        {
            return StatementSearch.Unavailable;
        }

        var valid = Validate(prefix, limit);
        if (valid.IsFailure)
        {
            return valid.Error;
        }

        var (folded, take) = valid.Value;
        var tenant = TenantEventFeed.Normalize(tenantId);
        var account = await store.AccountAsync(accountId, ct);
        if (account is null || account.TenantId != tenant)
        {
            return Result.Success<IReadOnlyList<MerchantSuggestion>>([]);
        }

        var found = await store.SuggestMerchantsAsync(
            new MerchantSuggestionQuery(tenant, accountId, folded, folded.Length >= MinFuzzyLength, take, options.Budget), ct);
        return found.TimedOut ? TimedOut : Result.Success(found.Items);
    }
}
