using System.Text.RegularExpressions;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Ledger.Domain;

namespace Lab.Replay.Tests;

/// <summary>Guards on the corpus itself: it covers every event type and upcaster, stays anonymous and stays small enough for every CI run.</summary>
public sealed partial class CorpusTests
{
    private const long MaxCorpusBytes = 2 * 1024 * 1024;

    /// <summary>Event types that no handler raises today, so no recording can contain them. A new producer must take the type off this list.</summary>
    private static readonly string[] WithoutProducer = ["deposit.matured.v1"];

    private static readonly string[] Files = [Corpus.Accounts, Corpus.Ledger, Corpus.LedgerJournals];

    private static IEnumerable<string> Text() => Files.Select(f => File.ReadAllText(Path.Combine(Corpus.Directory, f)));

    public static TheoryData<string, string> Services => new()
    {
        { "accounts", Corpus.Accounts },
        { "ledger", Corpus.Ledger },
    };

    private static EventTypeRegistry RegistryOf(string service) =>
        new([service == "accounts" ? typeof(Account).Assembly : typeof(FundHold).Assembly]);

    private static IEnumerable<string> Known(EventTypeRegistry registry, System.Reflection.Assembly assembly) =>
        assembly.GetTypes().Where(t => !t.IsAbstract && typeof(IDomainEvent).IsAssignableFrom(t)).Select(registry.NameOf);

    [Theory]
    [MemberData(nameof(Services))]
    public void Every_event_type_a_service_can_write_appears_in_the_corpus(string service, string file)
    {
        var assembly = service == "accounts" ? typeof(Account).Assembly : typeof(FundHold).Assembly;
        var recorded = Corpus.Events(file).Select(e => e.Type).ToHashSet(StringComparer.Ordinal);

        Known(RegistryOf(service), assembly).Except(WithoutProducer).Where(t => !recorded.Contains(t)).ShouldBeEmpty();
    }

    [Fact]
    public void Every_upcaster_starts_from_a_type_the_corpus_holds()
    {
        var recorded = Corpus.Events(Corpus.Accounts).Select(e => e.Type).ToHashSet(StringComparer.Ordinal);

        AccountUpcasters.All.Select(u => u.FromType).Where(t => !recorded.Contains(t)).ShouldBeEmpty();
    }

    [Fact]
    public void The_corpus_carries_only_stable_ids_and_no_personal_data()
    {
        foreach (var text in Text())
        {
            text.ShouldNotContain("@");
            Guids().Matches(text).Select(m => m.Value.Replace("-", "", StringComparison.Ordinal))
                .Where(g => !g.StartsWith("00000000000040008000", StringComparison.Ordinal)).ShouldBeEmpty();
        }
    }

    [Fact]
    public void The_corpus_stays_small_enough_for_every_ci_run() =>
        Files.Sum(f => new FileInfo(Path.Combine(Corpus.Directory, f)).Length).ShouldBeLessThan(MaxCorpusBytes);

    [GeneratedRegex("(?<![0-9a-fA-F])([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32})(?![0-9a-fA-F])")]
    private static partial Regex Guids();
}
