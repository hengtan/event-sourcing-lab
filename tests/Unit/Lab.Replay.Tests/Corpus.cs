using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lab.EventSourcing;

namespace Lab.Replay.Tests;

/// <summary>One stored event exactly as the store keeps it: the type name it was written with and its raw JSON payload, never the class.</summary>
public sealed record CorpusEvent(long Position, string Stream, long Revision, string Type, JsonObject Data, JsonObject? Metadata)
{
    public bool IsIn(string category) => Stream.StartsWith(category + "-", StringComparison.Ordinal);

    /// <summary>Reads the event as the store would, handing the upcasters the first event of its stream when an old version needs it.</summary>
    public SubscribedEvent Read(EventSerializer serializer, CorpusEvent? streamHead = null) =>
        new(Position, new StreamId(Stream), Revision,
            serializer.Deserialize(Type, Encoding.UTF8.GetBytes(Data.ToJsonString()), streamHead is null ? [] : Encoding.UTF8.GetBytes(streamHead.Data.ToJsonString())),
            Metadata is null ? EventMetadata.Empty : EventSerializer.DeserializeMetadata(Encoding.UTF8.GetBytes(Metadata.ToJsonString())));

    public JsonObject ToJson() => new()
    {
        ["position"] = Position,
        ["stream"] = Stream,
        ["revision"] = Revision,
        ["type"] = Type,
        ["data"] = Data.DeepClone(),
        ["metadata"] = Metadata?.DeepClone(),
    };

    public static CorpusEvent FromJson(JsonObject o) => new(
        o["position"]!.GetValue<long>(), o["stream"]!.GetValue<string>(), o["revision"]!.GetValue<long>(), o["type"]!.GetValue<string>(),
        o["data"]!.AsObject(), o["metadata"] as JsonObject);
}

public sealed record CorpusPosting(string Account, long Amount);

/// <summary>A journal the ledger booked, without its random row id: the reference is what identifies it in the book.</summary>
public sealed record CorpusJournal(string Reference, string Tenant, string Currency, string Memo, DateTimeOffset At, CorpusPosting[] Postings);

public static class Corpus
{
    public const string Accounts = "accounts.jsonl";
    public const string Ledger = "ledger.jsonl";
    public const string LedgerJournals = "ledger-journals.jsonl";

    public static string Directory => Path.Combine(Repo.Project, "corpus");

    public static IReadOnlyList<CorpusEvent> Events(string file) =>
        [.. Lines(file).Select(l => CorpusEvent.FromJson(JsonNode.Parse(l)!.AsObject()))];

    /// <summary>Revision 0 of every stream in the corpus, the event an <see cref="IStreamHeadUpcaster"/> reads facts such as the currency from.</summary>
    public static IReadOnlyDictionary<string, CorpusEvent> Heads(IEnumerable<CorpusEvent> events) =>
        events.Where(e => e.Revision == 0).ToDictionary(e => e.Stream, StringComparer.Ordinal);

    public static IReadOnlyList<CorpusJournal> Journals() =>
        [.. Lines(LedgerJournals).Select(l => System.Text.Json.JsonSerializer.Deserialize<CorpusJournal>(l, Canonical.Options)!)];

    private static IEnumerable<string> Lines(string file) =>
        File.ReadLines(Path.Combine(Directory, file)).Where(l => l.Length > 0);
}

/// <summary>
/// Replaces every id with a stable one in order of first appearance, so two recordings of the same scenario produce the same file and no
/// random or real id leaves the machine that recorded it. A guid keeps its spelling: with dashes, or as the 32 hex digits of the "N" format.
/// </summary>
public sealed partial class IdMap
{
    private readonly Dictionary<Guid, Guid> _ids = [];

    public string Apply(string text) => Ids().Replace(text, m =>
    {
        var dashed = m.Value.Contains('-', StringComparison.Ordinal);
        var stable = Map(Guid.Parse(m.Value));
        return dashed ? stable.ToString("D") : stable.ToString("N");
    });

    private Guid Map(Guid id)
    {
        if (!_ids.TryGetValue(id, out var stable))
        {
            stable = Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"00000000-0000-4000-8000-{_ids.Count + 1:D12}"));
            _ids[id] = stable;
        }

        return stable;
    }

    [GeneratedRegex("(?<![0-9a-fA-F])([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32})(?![0-9a-fA-F])")]
    private static partial Regex Ids();
}

public static class Repo
{
    public static string Root { get; } = FindRoot();

    public static string Project => Path.Combine(Root, "tests", "Unit", "Lab.Replay.Tests");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EventSourcingLab.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("EventSourcingLab.sln not found above the test binaries.");
    }
}
