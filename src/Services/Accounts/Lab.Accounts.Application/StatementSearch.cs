using System.Globalization;
using System.Text;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

/// <summary>Which text search configuration an account's lines are indexed with. It is fixed when the account opens, from its tenant's locale.</summary>
public sealed record SearchAccount(Guid AccountId, string TenantId, Guid HolderId, string Config);

/// <summary>
/// One statement line as the search index stores it. <see cref="Merchant"/> carries weight A and <see cref="Reference"/> weight B;
/// <see cref="Fuzzy"/> is both, lower case and without accents, for the trigram fallback.
/// </summary>
public sealed record SearchLine(
    string TenantId, Guid AccountId, long Revision, string Kind, string EventType, decimal Amount, DateTimeOffset At,
    string? Reference, string? Merchant, Guid? CounterpartyAccountId, string? CorrelationId, string Config, string Fuzzy)
{
    public static SearchLine Of(SearchAccount account, StatementLine line) => new(
        account.TenantId, account.AccountId, line.Revision ?? 0, line.Kind, line.EventType ?? line.Kind, line.Amount, line.At,
        line.Reference, line.Merchant, line.CounterpartyAccountId, line.CorrelationId, account.Config,
        SearchText.Fold($"{line.Merchant} {line.Reference}"));
}

public enum SearchMode
{
    FullText,
    Fuzzy,
}

public sealed record StatementSearchQuery(string TenantId, Guid AccountId, string Config, string Text, SearchMode Mode, int Offset, int Take);

public sealed record StatementSearchHit(SearchLine Line, double Rank);

public interface IStatementSearchStore
{
    /// <summary>False when no store can run the query, so the endpoint answers 503 instead of pretending nothing matched.</summary>
    bool Searchable { get; }

    Task<SearchAccount?> AccountAsync(Guid accountId, CancellationToken ct);

    /// <summary>Atomic: the account, the line and the checkpoint commit together, or none does. Applying the same position twice changes nothing.</summary>
    Task ApplyAsync(string projection, long position, SearchAccount? opened, SearchLine? line, CancellationToken ct);

    /// <summary>Lines of one account in one tenant that match, best first, with a total order so offsets page without gaps or repeats.</summary>
    Task<IReadOnlyList<StatementSearchHit>> SearchAsync(StatementSearchQuery query, CancellationToken ct);

    Task<bool> AnyFullTextMatchAsync(StatementSearchQuery query, CancellationToken ct);

    /// <summary>Distinct merchants of one account in one tenant that start with the prefix, then the closest by trigram, within the query budget.</summary>
    Task<MerchantSuggestions> SuggestMerchantsAsync(MerchantSuggestionQuery query, CancellationToken ct);

    Task<long?> GetCheckpointAsync(string projection, CancellationToken ct);

    Task ResetAsync(string projection, CancellationToken ct);
}

/// <summary>Keeps the rows the projection would index, which is what the replay suite checks. It cannot rank text, so it reports itself as not searchable.</summary>
public sealed class InMemoryStatementSearchStore : IStatementSearchStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, SearchAccount> _accounts = [];
    private readonly SortedDictionary<string, SearchLine> _lines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _checkpoints = [];

    public bool Searchable => false;

    public IReadOnlyList<SearchLine> Lines()
    {
        lock (_gate)
        {
            return [.. _lines.Values];
        }
    }

    public Task<SearchAccount?> AccountAsync(Guid accountId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_accounts.GetValueOrDefault(accountId));
        }
    }

    public Task ApplyAsync(string projection, long position, SearchAccount? opened, SearchLine? line, CancellationToken ct)
    {
        lock (_gate)
        {
            if (opened is not null)
            {
                _accounts[opened.AccountId] = opened;
            }

            if (line is not null)
            {
                _lines.TryAdd($"{line.TenantId}:{line.AccountId}:{line.Revision.ToString("D19", CultureInfo.InvariantCulture)}", line);
            }

            _checkpoints[projection] = position;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StatementSearchHit>> SearchAsync(StatementSearchQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StatementSearchHit>>([]);

    public Task<bool> AnyFullTextMatchAsync(StatementSearchQuery query, CancellationToken ct) => Task.FromResult(false);

    public Task<MerchantSuggestions> SuggestMerchantsAsync(MerchantSuggestionQuery query, CancellationToken ct) =>
        Task.FromResult(MerchantSuggestions.Empty);

    public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<long?>(_checkpoints.TryGetValue(projection, out var p) ? p : null);
        }
    }

    public Task ResetAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            _accounts.Clear();
            _lines.Clear();
            _checkpoints.Remove(projection);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Gives the locale a tenant writes in. The API wires the tenant catalog; without it every tenant gets the platform baseline, pt-BR.</summary>
public interface IStatementSearchLanguage
{
    string LocaleOf(string tenantId);
}

public sealed class PlatformSearchLanguage : IStatementSearchLanguage
{
    public const string Locale = "pt-BR";

    public string LocaleOf(string tenantId) => Locale;
}

public static class SearchConfigs
{
    public const string Portuguese = "lab_portuguese";
    public const string English = "lab_english";
    public const string Simple = "lab_simple";

    public static IReadOnlyList<string> All { get; } = [Portuguese, English, Simple];

    /// <summary>pt-* stems as Portuguese, en-* as English, and any other language only folds case and accents, because a wrong stemmer is worse than none.</summary>
    public static string For(string? locale) => (locale ?? string.Empty).Split('-', '_')[0].ToLowerInvariant() switch
    {
        "pt" => Portuguese,
        "en" => English,
        _ => Simple,
    };
}

public static class SearchText
{
    private const string Accented = "àáâãäåçèéêëìíîïñòóôõöùúûüýÿāăąćĉċčďēĕėęěĝğġģĥĩīĭįĵķĺļľńņňōŏőŕŗřśŝşšţťũūŭůűųŵŷźżž";
    private const string Plain = "aaaaaaceeeeiiiinooooouuuuyyaaaccccdeeeeegggghiiiijklllnnnooorrrssssttuuuuuuwyzzz";

    /// <summary>
    /// Lower case, no accents, single spaces. Used for the trigram column and the fuzzy query, so both sides fold the same way. The table
    /// covers Latin-1 and Latin Extended-A by hand, because the service runs with invariant globalization and cannot decompose characters.
    /// </summary>
    public static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = true;
        foreach (var raw in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(raw) || char.IsControl(raw))
            {
                if (!space)
                {
                    builder.Append(' ');
                    space = true;
                }

                continue;
            }

            var c = char.ToLowerInvariant(raw);
            var at = Accented.IndexOf(c, StringComparison.Ordinal);
            builder.Append(at >= 0 ? Plain[at] : c);
            space = false;
        }

        return builder.ToString().TrimEnd();
    }
}

/// <summary>
/// Indexes every statement line into the tenant's search store, keyed by tenant, account and revision. A replay writes the same rows
/// again instead of new ones, so a rebuild from the event store gives back the same index.
/// </summary>
public sealed class StatementSearchProjection(IStatementSearchStore store, IStatementSearchLanguage language) : IProjection
{
    public const string ProjectionName = "accounts-statement-search";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public async Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        var accountId = Guid.Parse(AccountKeys.IdOf(e.Stream));
        var opened = e.Data is AccountOpened o
            ? new SearchAccount(accountId, TenantEventFeed.Normalize(o.TenantId), o.HolderId, SearchConfigs.For(language.LocaleOf(o.TenantId)))
            : null;
        var account = opened ?? await store.AccountAsync(accountId, ct)
            ?? throw new InvalidOperationException($"Event {e.Data.GetType().Name} arrived before AccountOpened on {e.Stream}.");

        var line = opened is null && StatementLines.Of(e) is { } l ? SearchLine.Of(account, l) : null;
        await store.ApplyAsync(Name, e.Position, opened, line, ct);
    }

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}

public sealed record StatementSearchPage(string Match, IReadOnlyList<StatementSearchHit> Hits, int Offset, int Limit, int? NextOffset);

public static class StatementSearchMatches
{
    public const string FullText = "fulltext";
    public const string Fuzzy = "fuzzy";
    public const string None = "none";
}

/// <summary>
/// Full text first. Only when the words match no line at all does it fall back to trigram similarity, so a typo still finds the merchant
/// but a real match is never diluted by near misses.
/// </summary>
public sealed class StatementSearch(IStatementSearchStore store)
{
    public const int MaxQueryLength = 100;
    public const int MinFuzzyLength = 3;
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;
    public const int MaxOffset = 1000;

    public static readonly Error Unavailable = Error.Unavailable("search.unavailable", "Statement search needs Postgres, and none is configured.");

    public static readonly Error InvalidQuery = Error.Validation("search.invalid_query", $"q must have between 1 and {MaxQueryLength} characters.");

    public static readonly Error InvalidLimit = Error.Validation("search.invalid_limit", $"limit must be between 1 and {MaxLimit}.");

    public static readonly Error InvalidOffset = Error.Validation("search.invalid_offset", $"offset must be between 0 and {MaxOffset}.");

    public bool Available => store.Searchable;

    public static Result<(string Text, int Limit, int Offset)> Validate(string? q, int? limit, int? offset)
    {
        var text = SearchText.Fold(q ?? string.Empty);
        if (text.Length is 0 || (q ?? string.Empty).Trim().Length > MaxQueryLength)
        {
            return InvalidQuery;
        }

        var take = limit ?? DefaultLimit;
        if (take is < 1 or > MaxLimit)
        {
            return InvalidLimit;
        }

        var skip = offset ?? 0;
        return skip is < 0 or > MaxOffset ? InvalidOffset : (text, take, skip);
    }

    public async Task<Result<StatementSearchPage>> SearchAsync(string tenantId, Guid accountId, string? q, int? limit, int? offset, CancellationToken ct)
    {
        if (!Available)
        {
            return Unavailable;
        }

        var valid = Validate(q, limit, offset);
        if (valid.IsFailure)
        {
            return valid.Error;
        }

        var (text, take, skip) = valid.Value;
        var tenant = TenantEventFeed.Normalize(tenantId);
        var account = await store.AccountAsync(accountId, ct);
        if (account is null || account.TenantId != tenant)
        {
            return new StatementSearchPage(StatementSearchMatches.None, [], skip, take, null);
        }

        var query = new StatementSearchQuery(tenant, accountId, account.Config, q!.Trim(), SearchMode.FullText, skip, take + 1);
        var hits = await store.SearchAsync(query, ct);
        var match = StatementSearchMatches.FullText;
        if (hits.Count == 0 && text.Length >= MinFuzzyLength && !await store.AnyFullTextMatchAsync(query, ct))
        {
            hits = await store.SearchAsync(query with { Text = text, Mode = SearchMode.Fuzzy }, ct);
            match = StatementSearchMatches.Fuzzy;
        }

        if (hits.Count == 0 && (skip == 0 || match == StatementSearchMatches.Fuzzy))
        {
            match = StatementSearchMatches.None;
        }

        var more = hits.Count > take;
        return new StatementSearchPage(match, [.. hits.Take(take)], skip, take, more ? skip + take : null);
    }
}
