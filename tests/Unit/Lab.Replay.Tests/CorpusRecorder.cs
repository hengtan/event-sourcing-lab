using System.Text;
using System.Text.Json.Nodes;
using Lab.EventSourcing;
using Lab.SharedKernel;
using Lab.TestSupport;

namespace Lab.Replay.Tests;

/// <summary>
/// Records the corpus again from <see cref="Scenarios"/>. Off by default: the corpus is a fixture, and re-recording it is a deliberate change
/// made with REPLAY_RECORD=1 (make replay-record), reviewed like code and followed by make replay-approve.
/// </summary>
public sealed class CorpusRecorder
{
    public const string RecordVariable = "REPLAY_RECORD";

    public const string LegacyDepositType = "account.money-deposited.v1";

    [RequiresEnvFact(RecordVariable)]
    public async Task Record_the_corpus_from_the_scenarios()
    {
        var accounts = await Scenarios.AccountsAsync();
        var ledger = await Scenarios.LedgerAsync();
        var ids = new IdMap();

        Write(Corpus.Accounts, ids, ToCorpus(accounts.Registry, accounts.Log, StoredBeforeMinorUnits(accounts.LegacyAccount)).Select(e => Canonical.Line(e.ToJson())));
        Write(Corpus.Ledger, ids, ToCorpus(ledger.Registry, ledger.Log).Select(e => Canonical.Line(e.ToJson())));
        Write(Corpus.LedgerJournals, ids, ledger.Journals.Select(j => Canonical.Line(Canonical.ToNode(new CorpusJournal(
            j.Reference, j.TenantId, j.Currency, j.Memo, j.At, [.. j.Postings.Select(p => new CorpusPosting(p.Account, p.Amount))])))));
    }

    /// <summary>
    /// The legacy account's deposits are written the way the store kept them before the channel existed: the v1 name and a payload without
    /// channel or counterparty. That is the shape the upcaster has to lift on every read.
    /// </summary>
    private static Func<CorpusEvent, CorpusEvent> StoredBeforeTheChannel(Guid legacyAccount) => e =>
    {
        if (e.Stream != $"account-{legacyAccount}" || e.Type != "account.money-deposited.v2")
        {
            return e;
        }

        var data = e.Data.DeepClone().AsObject();
        data.Remove("channel");
        data.Remove("counterpartyAccountId");
        return e with { Type = LegacyDepositType, Data = data };
    };

    /// <summary>The version each money event had before amounts moved to minor units, and the fields that were decimal major units then.</summary>
    private static readonly Dictionary<string, (string OldType, (string Minor, string Major)[] Fields)> BeforeMinorUnits = new(StringComparer.Ordinal)
    {
        ["account.money-deposited.v3"] = ("account.money-deposited.v2", [("amountMinor", "amount")]),
        ["account.money-withdrawn.v2"] = ("account.money-withdrawn.v1", [("amountMinor", "amount")]),
        ["account.money-transferred.v2"] = ("account.money-transferred.v1", [("amountMinor", "amount")]),
        ["account.card-purchase-authorized.v2"] = ("account.card-purchase-authorized.v1", [("amountMinor", "amount")]),
        ["account.shard-swept.v2"] = ("account.shard-swept.v1", [("creditedMinor", "credited"), ("amountMinor", "amount")]),
        ["account-shard.credited.v2"] = ("account-shard.credited.v1", [("amountMinor", "amount"), ("totalMinor", "total")]),
    };

    /// <summary>
    /// Half of the money events of each type are written the way the store kept them before minor units: the old name, decimal major units
    /// and no currency. They alternate, first old then new, so both formats sit side by side in the same streams and every upcaster has
    /// something to lift. The legacy account's deposits are always old, since they also predate the channel.
    /// </summary>
    private static Func<CorpusEvent, CorpusEvent> StoredBeforeMinorUnits(Guid legacyAccount)
    {
        var beforeChannel = StoredBeforeTheChannel(legacyAccount);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return e =>
        {
            if (!BeforeMinorUnits.TryGetValue(e.Type, out var old))
            {
                return e;
            }

            var legacy = e.Stream == $"account-{legacyAccount}" && e.Type == "account.money-deposited.v3";
            var occurrence = legacy ? 0 : seen[e.Type] = seen.GetValueOrDefault(e.Type) + 1;
            if (!legacy && occurrence % 2 == 0)
            {
                return e;
            }

            var data = e.Data.DeepClone().AsObject();
            var currency = Currency.From(data["currency"]!.GetValue<string>());
            foreach (var (minor, major) in old.Fields)
            {
                data[major] = Money.Of(data[minor]!.GetValue<long>(), currency).ToMajor();
                data.Remove(minor);
            }

            data.Remove("currency");
            return beforeChannel(e with { Type = old.OldType, Data = data });
        };
    }

    private static IEnumerable<CorpusEvent> ToCorpus(EventTypeRegistry registry, IReadOnlyList<RecordedEvent> log, Func<CorpusEvent, CorpusEvent>? rewrite = null) =>
        log.Select((r, position) =>
        {
            var stored = new CorpusEvent(
                position, r.Stream.Value, r.Revision, registry.NameOf(r.Data.GetType()),
                JsonNode.Parse(EventSerializer.Serialize(r.Data))!.AsObject(),
                JsonNode.Parse(EventSerializer.SerializeMetadata(r.Metadata))!.AsObject());
            return rewrite?.Invoke(stored) ?? stored;
        });

    private static void Write(string file, IdMap ids, IEnumerable<string> lines)
    {
        Directory.CreateDirectory(Corpus.Directory);
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            text.Append(ids.Apply(line)).Append('\n');
        }

        File.WriteAllText(Path.Combine(Corpus.Directory, file), text.ToString(), new UTF8Encoding(false));
    }
}
