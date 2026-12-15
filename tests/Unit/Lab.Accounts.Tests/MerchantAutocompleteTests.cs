using Lab.Accounts.Application;

namespace Lab.Accounts.Tests;

public sealed class MerchantAutocompleteTests
{
    private static readonly MerchantAutocompleteOptions Options = new(TimeSpan.FromMilliseconds(150));

    [Theory]
    [InlineData(null, null, "search.invalid_prefix")]
    [InlineData("   ", null, "search.invalid_prefix")]
    [InlineData("pad", 0, "search.invalid_limit")]
    [InlineData("pad", 11, "search.invalid_limit")]
    public void Inputs_outside_the_limits_are_refused(string? prefix, int? limit, string code) =>
        MerchantAutocomplete.Validate(prefix, limit).Error.Code.ShouldBe(code);

    [Fact]
    public void A_prefix_longer_than_the_limit_is_refused() =>
        MerchantAutocomplete.Validate(new string('a', MerchantAutocomplete.MaxPrefixLength + 1), null).Error.Code.ShouldBe("search.invalid_prefix");

    [Fact]
    public void The_prefix_is_folded_and_the_default_list_has_eight_entries() =>
        MerchantAutocomplete.Validate("  CAFÉ São ", null).Value.ShouldBe(("cafe sao", MerchantAutocomplete.DefaultLimit));

    [Fact]
    public async Task Without_a_search_database_the_autocomplete_is_unavailable()
    {
        var result = await new MerchantAutocomplete(new InMemoryStatementSearchStore(), Options).SuggestAsync("br", Guid.NewGuid(), "pad", null, default);

        result.Error.ShouldBe(StatementSearch.Unavailable);
    }

    [Theory]
    [InlineData("pa", false)]
    [InlineData("pad", true)]
    [InlineData("padria", true)]
    public async Task Typo_tolerance_starts_at_three_characters_and_the_budget_reaches_the_store(string prefix, bool fuzzy)
    {
        var account = Guid.NewGuid();
        var store = new ScriptedStore(account, "br");

        var result = await new MerchantAutocomplete(store, Options).SuggestAsync("BR", account, prefix, 5, default);

        result.IsSuccess.ShouldBeTrue();
        store.Last.ShouldBe(new MerchantSuggestionQuery("br", account, prefix, fuzzy, 5, Options.Budget));
    }

    [Fact]
    public async Task An_account_of_another_tenant_gets_no_suggestion_even_inside_the_service()
    {
        var account = Guid.NewGuid();
        var store = new ScriptedStore(account, "br");

        var result = await new MerchantAutocomplete(store, Options).SuggestAsync("uk", account, "pad", null, default);

        result.Value.ShouldBeEmpty();
        store.Last.ShouldBeNull();
    }

    [Fact]
    public async Task Running_out_of_the_budget_is_a_503_and_not_an_empty_list()
    {
        var account = Guid.NewGuid();
        var store = new ScriptedStore(account, "br") { TimesOut = true };

        var result = await new MerchantAutocomplete(store, Options).SuggestAsync("br", account, "pad", null, default);

        result.Error.ShouldBe(MerchantAutocomplete.TimedOut);
        result.Error.Type.ShouldBe(Lab.SharedKernel.ErrorType.Unavailable);
    }

    private sealed class ScriptedStore(Guid account, string tenant) : IStatementSearchStore
    {
        public bool TimesOut { get; init; }

        public MerchantSuggestionQuery? Last { get; private set; }

        public bool Searchable => true;

        public Task<SearchAccount?> AccountAsync(Guid accountId, CancellationToken ct) =>
            Task.FromResult<SearchAccount?>(accountId == account ? new SearchAccount(account, tenant, Guid.NewGuid(), SearchConfigs.Portuguese) : null);

        public Task<MerchantSuggestions> SuggestMerchantsAsync(MerchantSuggestionQuery query, CancellationToken ct)
        {
            Last = query;
            return Task.FromResult(TimesOut
                ? new MerchantSuggestions([], TimedOut: true)
                : new MerchantSuggestions([new MerchantSuggestion("Padaria Estrela", MerchantSuggestionMatches.Prefix, 1, 3, DateTimeOffset.UnixEpoch)], false));
        }

        public Task ApplyAsync(string projection, long position, SearchAccount? opened, SearchLine? line, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<StatementSearchHit>> SearchAsync(StatementSearchQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StatementSearchHit>>([]);

        public Task<bool> AnyFullTextMatchAsync(StatementSearchQuery query, CancellationToken ct) => Task.FromResult(false);

        public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => Task.FromResult<long?>(null);

        public Task ResetAsync(string projection, CancellationToken ct) => Task.CompletedTask;
    }
}
