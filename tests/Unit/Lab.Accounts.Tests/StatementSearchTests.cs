using Lab.Accounts.Application;

namespace Lab.Accounts.Tests;

public sealed class StatementSearchTests
{
    [Theory]
    [InlineData("pt-BR", SearchConfigs.Portuguese)]
    [InlineData("pt_PT", SearchConfigs.Portuguese)]
    [InlineData("en-GB", SearchConfigs.English)]
    [InlineData("EN-us", SearchConfigs.English)]
    [InlineData("es-MX", SearchConfigs.Simple)]
    [InlineData("", SearchConfigs.Simple)]
    [InlineData(null, SearchConfigs.Simple)]
    public void The_locale_picks_the_text_search_configuration(string? locale, string expected) =>
        SearchConfigs.For(locale).ShouldBe(expected);

    [Fact]
    public void Folding_drops_accents_case_and_extra_space() =>
        SearchText.Fold("  Café   SÃO\tJoão\n").ShouldBe("cafe sao joao");

    [Theory]
    [InlineData(null, null, null, "search.invalid_query")]
    [InlineData("   ", null, null, "search.invalid_query")]
    [InlineData("padaria", 0, null, "search.invalid_limit")]
    [InlineData("padaria", 51, null, "search.invalid_limit")]
    [InlineData("padaria", null, -1, "search.invalid_offset")]
    [InlineData("padaria", null, 1001, "search.invalid_offset")]
    public void Inputs_outside_the_limits_are_refused(string? q, int? limit, int? offset, string code) =>
        StatementSearch.Validate(q, limit, offset).Error.Code.ShouldBe(code);

    [Fact]
    public void A_query_longer_than_the_limit_is_refused() =>
        StatementSearch.Validate(new string('a', StatementSearch.MaxQueryLength + 1), null, null).Error.Code.ShouldBe("search.invalid_query");

    [Fact]
    public void The_defaults_are_the_first_page_of_twenty()
    {
        var valid = StatementSearch.Validate(" Padaria ", null, null);

        valid.IsSuccess.ShouldBeTrue();
        valid.Value.ShouldBe(("padaria", StatementSearch.DefaultLimit, 0));
    }

    [Fact]
    public async Task The_in_memory_store_answers_that_search_is_unavailable()
    {
        var search = new StatementSearch(new InMemoryStatementSearchStore());

        var result = await search.SearchAsync("br", Guid.NewGuid(), "padaria", null, null, default);

        result.Error.ShouldBe(StatementSearch.Unavailable);
    }

    [Fact]
    public async Task Fuzzy_runs_only_when_no_word_matches_and_a_full_page_says_where_the_next_one_starts()
    {
        var account = Guid.NewGuid();
        var store = new ScriptedStore(account) { FullText = 3 };
        var search = new StatementSearch(store);

        var page = (await search.SearchAsync("BR", account, "padaria", 2, 0, default)).Value;

        page.Match.ShouldBe(StatementSearchMatches.FullText);
        page.Hits.Count.ShouldBe(2);
        page.NextOffset.ShouldBe(2);
        store.FuzzyCalls.ShouldBe(0);

        store.FullText = 0;
        store.Fuzzy = 1;
        var typo = (await search.SearchAsync("br", account, "padria", 2, 0, default)).Value;

        typo.Match.ShouldBe(StatementSearchMatches.Fuzzy);
        typo.NextOffset.ShouldBeNull();
        store.FuzzyCalls.ShouldBe(1);
        store.LastFuzzyText.ShouldBe("padria");
    }

    [Fact]
    public async Task An_account_of_another_tenant_finds_nothing_even_inside_the_service()
    {
        var account = Guid.NewGuid();
        var store = new ScriptedStore(account) { FullText = 3 };

        var page = (await new StatementSearch(store).SearchAsync("uk", account, "padaria", null, null, default)).Value;

        page.Match.ShouldBe(StatementSearchMatches.None);
        page.Hits.ShouldBeEmpty();
        store.FullTextCalls.ShouldBe(0);
    }

    private sealed class ScriptedStore(Guid account) : IStatementSearchStore
    {
        public int FullText { get; set; }

        public int Fuzzy { get; set; }

        public int FullTextCalls { get; private set; }

        public int FuzzyCalls { get; private set; }

        public string? LastFuzzyText { get; private set; }

        public bool Searchable => true;

        public Task<SearchAccount?> AccountAsync(Guid accountId, CancellationToken ct) =>
            Task.FromResult<SearchAccount?>(accountId == account ? new SearchAccount(account, "br", Guid.NewGuid(), SearchConfigs.Portuguese) : null);

        public Task ApplyAsync(string projection, long position, SearchAccount? opened, SearchLine? line, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<StatementSearchHit>> SearchAsync(StatementSearchQuery query, CancellationToken ct)
        {
            int count;
            if (query.Mode == SearchMode.FullText)
            {
                FullTextCalls++;
                count = FullText;
            }
            else
            {
                FuzzyCalls++;
                LastFuzzyText = query.Text;
                count = Fuzzy;
            }

            IReadOnlyList<StatementSearchHit> hits = [.. Enumerable.Range(1, Math.Min(count, query.Take)).Select(r => new StatementSearchHit(
                new SearchLine("br", account, r, "card-purchase", "CardPurchaseAuthorized", -1m, DateTimeOffset.UnixEpoch, null, "Padaria", null, null,
                    SearchConfigs.Portuguese, "padaria"), 1.0 / r))];
            return Task.FromResult(hits);
        }

        public Task<bool> AnyFullTextMatchAsync(StatementSearchQuery query, CancellationToken ct) => Task.FromResult(FullText > 0);

        public Task<MerchantSuggestions> SuggestMerchantsAsync(MerchantSuggestionQuery query, CancellationToken ct) =>
            Task.FromResult(MerchantSuggestions.Empty);

        public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => Task.FromResult<long?>(null);

        public Task ResetAsync(string projection, CancellationToken ct) => Task.CompletedTask;
    }
}
