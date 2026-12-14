using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lab.AgentTools;

public sealed record DivergenceRequest(Guid? ItemId, string? Currency, string? Reference, DateTimeOffset? AsOf, long? Revision, int MaxEvents, int WindowHours);

/// <summary>The ceilings of one explain_divergence call. They are lower than the ledger's own, so the tool is the tighter of the two limits.</summary>
public static class DivergenceBounds
{
    public const int DefaultEvents = 20;
    public const int MaxEvents = 50;
    public const int DefaultWindowHours = 24;
    public const int MaxWindowHours = 72;
    public const int MaxReferenceLength = 64;
}

public sealed record EvidenceItem(Guid Id, string Kind, string Subject, string Status, DateTimeOffset OpenedAt);

public sealed record EvidencePayoutEvent(long Revision, string Type, DateTimeOffset OccurredAt, bool Applied);

public sealed record EvidencePayout(
    Guid Id, Guid CustomerId, string Currency, long AmountMinor, string Destination, string? StatusAsOf, string? TransferId, string? FailureReason,
    int EventsApplied, long? LastRevisionApplied, int EventsTotal, IReadOnlyList<EvidencePayoutEvent> Events);

public sealed record EvidenceJournal(string Reference, DateTimeOffset At, long ClearingMinor, bool AfterAsOf);

public sealed record EvidenceBankLine(string Reference, string TransferId, long AmountMinor, string Currency, DateTimeOffset BookedAt);

/// <summary>What the ledger answers for one divergence. The tool reads it, explains it and masks it; it never sends it back anywhere.</summary>
public sealed record DivergenceEvidence(
    string TenantId, string Kind, string Reference, string? Currency, DateTimeOffset AsOf, long? Revision, DateTimeOffset WindowFrom, DateTimeOffset WindowTo,
    EvidenceItem? Item, EvidencePayout? Payout, IReadOnlyList<EvidenceJournal> PayoutJournals, long? BookSettledMinor, long? ClearingBalanceAsOfMinor,
    int ClearingJournalsApplied, IReadOnlyList<EvidenceJournal> ClearingJournalsNearby, bool Truncated, string BankStatement, EvidenceBankLine? BankLine);

public sealed record DivergenceExplanation(string LikelyCause, string Summary, long? DifferenceMinor, IReadOnlyList<string> Checks);

/// <summary>
/// Turns the facts of a divergence into a likely cause in plain language. It is a set of rules over the evidence, so it states a hypothesis
/// to check, never a verified cause, and it says so in its output.
/// </summary>
public static class DivergenceExplainer
{
    public static DivergenceExplanation Explain(DivergenceEvidence e)
    {
        var ccy = e.Currency ?? e.BankLine?.Currency ?? string.Empty;
        var at = Stamp(e.AsOf);
        var later = e.Payout?.Events.Where(x => !x.Applied).ToList() ?? [];
        var healed = later.Count > 0 ? $" After {at} the payout stream moved on: {string.Join(", ", later.Select(x => $"{x.Type} at revision {x.Revision}"))}." : string.Empty;

        if (e.BankStatement != "read" && e.Kind is not "None")
        {
            return new DivergenceExplanation(
                "bank_statement_unavailable",
                $"The bank statement could not be read ({e.BankStatement}), so the bank side of {e.Kind} is unknown and no cause can be told apart.{healed}",
                null, ["Read the statement again once the bank answers.", "Do not settle or release the held money on the book side alone."]);
        }

        switch (e.Kind)
        {
            case "UnknownAtLedger":
                return new DivergenceExplanation(
                    "transfer_unknown_to_ledger",
                    $"The bank reports a transfer of {Money(e.BankLine?.AmountMinor, ccy)} booked at {Stamp(e.BankLine?.BookedAt)}, and no payout of this tenant has that reference, so the ledger has no entry for it. The likely causes are a transfer made directly at the bank, or a reference that belongs to another tenant or was mistyped.",
                    e.BankLine?.AmountMinor, ["Ask the bank who initiated the transfer.", "Search the other tenants' payouts for the reference through their own operators."]);
            case "StatusMismatch":
                return StatusMismatch(e, ccy, at, healed);
            case "MissingAtBank":
                return new DivergenceExplanation(
                    "missing_from_bank_statement",
                    $"The book moved {Money(e.BookSettledMinor, ccy)} to clearing for this payout, and the bank statement lists no such transfer. Either the statement does not list it yet, or the bank reversed or never made it.{healed}",
                    e.BookSettledMinor.HasValue ? -e.BookSettledMinor.Value : null,
                    ["Ask the bank for the transfer by reference.", "If the bank confirms it never paid, the correction is a compensating journal, never an edit."]);
            case "AmountMismatch":
                return AmountMismatch(e, ccy, healed);
            case "None":
                return new DivergenceExplanation(
                    "no_divergence",
                    $"On these facts the book and the bank agree for this reference as of {at}.{healed}", 0, []);
            default:
                return new DivergenceExplanation(
                    "not_a_book_divergence",
                    $"This item is of kind {e.Kind}, which is not a comparison between the book and the bank. The facts are listed, and no cause is guessed.{healed}",
                    null, ["Read the item's history in the ops queue."]);
        }
    }

    private static DivergenceExplanation StatusMismatch(DivergenceEvidence e, string ccy, string at, string healed)
    {
        var bank = Money(e.BankLine?.AmountMinor, ccy);
        var booked = Stamp(e.BankLine?.BookedAt);
        return e.Payout?.StatusAsOf switch
        {
            "Failed" => new DivergenceExplanation(
                "settled_after_failure",
                $"The bank settled {bank} at {booked}, but at {at} the payout had already failed ({e.Payout.FailureReason}) and the money went back to the wallet. Money may have left twice, once through the bank and once spendable again in the wallet.{healed}",
                e.BankLine?.AmountMinor, ["Confirm the settlement with the bank before anything else.", "Hold the customer's wallet balance while the case is open."]),
            "Settled" => new DivergenceExplanation(
                "settled_event_without_journal",
                $"At {at} the payout stream already says settled, and the book has no settle journal. The event was recorded and the journal that should follow it was not posted.{healed}",
                e.BankLine?.AmountMinor, ["Retry the settlement step, which is idempotent by reference."]),
            null => new DivergenceExplanation(
                "payout_not_requested_yet",
                $"The bank settled {bank} at {booked}, and at {at} the payout had no event yet. Ask about a later instant or revision to see it.{healed}",
                e.BankLine?.AmountMinor, ["Ask again with a later asOf."]),
            var status => new DivergenceExplanation(
                "settlement_not_applied",
                $"The bank settled {bank} at {booked}, but at {at} the payout was still {status} and the book has no settle journal. The settlement webhook most likely never arrived or was not applied, so the money is still held.{healed}",
                e.BankLine?.AmountMinor, ["Look for an unapplied bank webhook for this reference.", "The item closes itself once the settlement is applied and the reconciliation runs again."]),
        };
    }

    private static DivergenceExplanation AmountMismatch(DivergenceEvidence e, string ccy, string healed)
    {
        var bank = e.BankLine?.AmountMinor ?? 0;
        var book = e.BookSettledMinor ?? 0;
        var diff = bank - book;
        return diff < 0
            ? new DivergenceExplanation(
                "fee_deducted_by_bank",
                $"The bank settled {Money(bank, ccy)}, {Money(-diff, ccy)} less than the {Money(book, ccy)} the book moved to clearing. The usual cause is a fee or an exchange charge the bank took from the transfer that the book never posted as a fee.{healed}",
                diff, ["Compare the difference with the bank's fee schedule.", "Book the fee as its own compensating journal if the bank confirms it."])
            : new DivergenceExplanation(
                "bank_settled_more",
                $"The bank settled {Money(bank, ccy)}, {Money(diff, ccy)} more than the {Money(book, ccy)} the book moved to clearing. The likely causes are a duplicate transfer or a correction made at the bank.{healed}",
                diff, ["Ask the bank whether the reference was paid twice."]);
    }

    private static string Money(long? minor, string ccy) =>
        minor is null ? "an unknown amount" : $"{minor.Value.ToString(CultureInfo.InvariantCulture)} {ccy} minor units";

    private static string Stamp(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "an unknown time";
}

/// <summary>Keeps only enough of an identifier to tell two apart. Nothing that names or reaches a person leaves the tool whole.</summary>
public static class Masking
{
    public static string Tail(string? value, int keep = 4) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= keep ? new string('*', value.Length) : "****" + value[^keep..];

    public static string Destination(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= 6 ? "****" : value[..2] + "****" + value[^2..];
}

public static class DivergenceTool
{
    public const string Name = "explain_divergence";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "itemId", "tenant", "currency", "reference", "asOf", "revision", "maxEvents", "windowHours" };

    public static McpTool Create(ILedgerReader reader) => new(
        Name,
        "Explains one divergence between the book and the bank: the payout rebuilt from its events as of an instant or revision, the clearing balance at that instant, the ledger entry or its absence, the bank line, and a likely cause in plain language. Read-only, bounded and masked.",
        AgentScopes.ReconciliationRead,
        Schema(),
        async (args, agent, ct) =>
        {
            var request = Parse(args, agent);
            var text = await reader.DivergenceEvidenceAsync(agent.Tenant, request, ct);
            var evidence = Read(text);
            if (!string.Equals(evidence.TenantId, agent.Tenant, StringComparison.Ordinal))
            {
                throw new ToolForbiddenException("the ledger answered for another tenant, and the answer was discarded");
            }

            return Render(evidence, request).ToJsonString();
        });

    /// <summary>The ledger always sends the item, the payout and the bank line, each with <c>found</c>. A part that was not found is read as absent.</summary>
    public static DivergenceEvidence Read(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject answer)
        {
            throw new LedgerReadException(502);
        }

        foreach (var part in new[] { "item", "payout", "bankLine" })
        {
            if (answer[part] is JsonObject found && found["found"] is JsonValue flag && flag.TryGetValue<bool>(out var present) && !present)
            {
                answer[part] = null;
            }
        }

        return answer.Deserialize<DivergenceEvidence>(Json) ?? throw new LedgerReadException(502);
    }

    public static DivergenceRequest Parse(JsonObject args, AgentPrincipal agent)
    {
        if (args.Select(a => a.Key).FirstOrDefault(k => !Allowed.Contains(k)) is { } unknown)
        {
            throw new ToolInputException($"unknown argument {unknown}.");
        }

        if (Text(args, "tenant") is { } tenant && !string.Equals(tenant, agent.Tenant, StringComparison.Ordinal))
        {
            throw new ToolForbiddenException("this agent may only read its own tenant");
        }

        Guid? itemId = Text(args, "itemId") is { } item
            ? Guid.TryParse(item, out var parsed) ? parsed : throw new ToolInputException("itemId must be a UUID.")
            : null;
        var currency = Text(args, "currency");
        if (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetter)))
        {
            throw new ToolInputException("currency must be a three letter code.");
        }

        var reference = Text(args, "reference");
        if (reference is not null && (reference.Length is 0 or > DivergenceBounds.MaxReferenceLength || !reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':' or '_')))
        {
            throw new ToolInputException($"reference must be 1 to {DivergenceBounds.MaxReferenceLength} letters, digits, '-', ':' or '_'.");
        }

        DateTimeOffset? asOf = Text(args, "asOf") is { } when
            ? DateTimeOffset.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? instant : throw new ToolInputException("asOf must be an ISO 8601 instant.")
            : null;

        if (itemId is null && (currency is null || reference is null || asOf is null))
        {
            throw new ToolInputException("pass itemId, or currency, reference and asOf.");
        }

        if (itemId is not null && (currency is not null || reference is not null))
        {
            throw new ToolInputException("pass itemId alone, or currency, reference and asOf, not both.");
        }

        var revision = Number(args, "revision", 0, long.MaxValue);
        var maxEvents = (int)(Number(args, "maxEvents", 1, DivergenceBounds.MaxEvents) ?? DivergenceBounds.DefaultEvents);
        var windowHours = (int)(Number(args, "windowHours", 1, DivergenceBounds.MaxWindowHours) ?? DivergenceBounds.DefaultWindowHours);
        return new DivergenceRequest(itemId, currency?.ToUpperInvariant(), reference, asOf, revision, maxEvents, windowHours);
    }

    private static string? Text(JsonObject args, string name) =>
        args[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var text) => text.Trim(),
            _ => throw new ToolInputException($"{name} must be a string."),
        };

    private static long? Number(JsonObject args, string name, long min, long max) =>
        args[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<long>(out var n) && n >= min && n <= max => n,
            _ => throw new ToolInputException($"{name} must be a whole number from {min} to {max}."),
        };

    /// <summary>
    /// The answer the agent sees. Lists are cut to the bound even if the ledger sent more, the customer, destination and bank transfer id are
    /// masked, and free text from the ops item is left out because it is written by people and systems, not by this tool.
    /// </summary>
    public static JsonObject Render(DivergenceEvidence e, DivergenceRequest request)
    {
        var explanation = DivergenceExplainer.Explain(e);
        var events = e.Payout?.Events ?? [];
        var settle = e.PayoutJournals.FirstOrDefault(j => j.Reference.EndsWith(":settle", StringComparison.Ordinal));
        return new JsonObject
        {
            ["tenant"] = e.TenantId,
            ["target"] = new JsonObject
            {
                ["itemId"] = e.Item?.Id.ToString(),
                ["itemStatus"] = e.Item?.Status,
                ["kind"] = e.Kind,
                ["reference"] = e.Reference,
                ["currency"] = e.Currency,
            },
            ["asOf"] = e.AsOf,
            ["revision"] = e.Revision,
            ["window"] = new JsonObject { ["from"] = e.WindowFrom, ["to"] = e.WindowTo, ["maxEvents"] = request.MaxEvents },
            ["balanceAsOf"] = new JsonObject
            {
                ["account"] = "clearing",
                ["currency"] = e.Currency,
                ["amountMinor"] = e.ClearingBalanceAsOfMinor,
                ["journalsApplied"] = e.ClearingJournalsApplied,
                ["rebuiltFrom"] = "journals posted at or before asOf",
            },
            ["payoutAsOf"] = e.Payout is { } p
                ? new JsonObject
                {
                    ["payoutId"] = p.Id.ToString(),
                    ["customer"] = Masking.Tail(p.CustomerId.ToString("N")),
                    ["destination"] = Masking.Destination(p.Destination),
                    ["amountMinor"] = p.AmountMinor,
                    ["status"] = p.StatusAsOf,
                    ["transferId"] = Masking.Tail(p.TransferId),
                    ["eventsApplied"] = p.EventsApplied,
                    ["lastRevisionApplied"] = p.LastRevisionApplied,
                    ["eventsInStream"] = p.EventsTotal,
                    ["rebuiltFrom"] = "payout events up to asOf and revision",
                }
                : null,
            ["events"] = new JsonArray([.. events.Take(request.MaxEvents).Select(x => (JsonNode)new JsonObject
            {
                ["revision"] = x.Revision, ["type"] = x.Type, ["occurredAt"] = x.OccurredAt, ["applied"] = x.Applied,
            })]),
            ["ledgerEntry"] = new JsonObject
            {
                ["found"] = settle is not null && !settle.AfterAsOf,
                ["reference"] = settle?.Reference,
                ["at"] = settle?.At,
                ["clearingMinor"] = settle?.ClearingMinor,
                ["postedAfterAsOf"] = settle?.AfterAsOf,
            },
            ["payoutJournals"] = new JsonArray([.. e.PayoutJournals.Take(request.MaxEvents).Select(Journal)]),
            ["clearingJournalsNearby"] = new JsonArray([.. e.ClearingJournalsNearby.Take(request.MaxEvents).Select(Journal)]),
            ["bankLine"] = new JsonObject
            {
                ["statement"] = e.BankStatement,
                ["found"] = e.BankLine is not null,
                ["transferId"] = Masking.Tail(e.BankLine?.TransferId),
                ["amountMinor"] = e.BankLine?.AmountMinor,
                ["currency"] = e.BankLine?.Currency,
                ["bookedAt"] = e.BankLine?.BookedAt,
                ["readAsOf"] = "now: a bank statement has no history to replay",
            },
            ["truncated"] = e.Truncated || events.Count > request.MaxEvents || e.ClearingJournalsNearby.Count > request.MaxEvents,
            ["explanation"] = new JsonObject
            {
                ["likelyCause"] = explanation.LikelyCause,
                ["summary"] = explanation.Summary,
                ["differenceMinor"] = explanation.DifferenceMinor,
                ["checks"] = new JsonArray([.. explanation.Checks.Select(c => (JsonNode)JsonValue.Create(c))]),
                ["basis"] = "rule-based hypothesis over the evidence above, not a verified cause",
            },
        };
    }

    private static JsonNode Journal(EvidenceJournal j) =>
        new JsonObject { ["reference"] = j.Reference, ["at"] = j.At, ["clearingMinor"] = j.ClearingMinor, ["afterAsOf"] = j.AfterAsOf };

    private static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["itemId"] = new JsonObject { ["type"] = "string", ["format"] = "uuid", ["description"] = "A reconciliation item id. Alone, or use currency, reference and asOf." },
            ["tenant"] = new JsonObject { ["type"] = "string", ["description"] = "Optional. Must be the token's tenant; any other is refused." },
            ["currency"] = new JsonObject { ["type"] = "string", ["minLength"] = 3, ["maxLength"] = 3 },
            ["reference"] = new JsonObject { ["type"] = "string", ["maxLength"] = DivergenceBounds.MaxReferenceLength, ["description"] = "The bank reference of the payout." },
            ["asOf"] = new JsonObject { ["type"] = "string", ["format"] = "date-time", ["description"] = "The instant to rebuild. Defaults to when the item was opened." },
            ["revision"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "Stop the payout replay at this stream revision." },
            ["maxEvents"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = DivergenceBounds.MaxEvents },
            ["windowHours"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = DivergenceBounds.MaxWindowHours },
        },
        ["additionalProperties"] = false,
    };
}
