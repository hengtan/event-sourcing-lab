using System.Text.Json;
using System.Text.Json.Nodes;
using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public static class AccountUpcasters
{
    public static IEnumerable<IEventUpcaster> All { get; } =
    [
        new DelegateEventUpcaster("account.money-deposited.v1", "account.money-deposited.v2",
            payload => payload["channel"] ??= DepositChannels.Legacy),
        new MinorUnitsUpcaster("account.money-deposited.v2", "account.money-deposited.v3", ("amount", "amountMinor")),
        new MinorUnitsUpcaster("account.money-withdrawn.v1", "account.money-withdrawn.v2", ("amount", "amountMinor")),
        new MinorUnitsUpcaster("account.money-transferred.v1", "account.money-transferred.v2", ("amount", "amountMinor")),
        new MinorUnitsUpcaster("account.card-purchase-authorized.v1", "account.card-purchase-authorized.v2", ("amount", "amountMinor")),
        new MinorUnitsUpcaster("account.shard-swept.v1", "account.shard-swept.v2", ("credited", "creditedMinor"), ("amount", "amountMinor")),
        new MinorUnitsUpcaster("account-shard.credited.v1", "account-shard.credited.v2", ("amount", "amountMinor"), ("total", "totalMinor")),
    ];
}

/// <summary>
/// Lifts an event stored with decimal major units to the version with long minor units. The currency comes from the first event of the
/// stream (account or shard opened), because the old payload never carried it. The conversion is exact or it fails: an amount with more
/// decimals than the currency allows, a missing or unknown currency, or a value that does not fit a long throws <see cref="EventUpcastException"/>.
/// </summary>
public sealed class MinorUnitsUpcaster(string fromType, string toType, params (string Major, string Minor)[] fields) : IStreamHeadUpcaster
{
    public string FromType => fromType;

    public string ToType => toType;

    public JsonObject Upcast(JsonObject payload) =>
        throw new EventUpcastException(fromType, "the currency lives in the first event of the stream, which was not given.");

    public JsonObject Upcast(JsonObject payload, JsonObject streamHead)
    {
        var code = streamHead["currency"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (!Currency.TryFrom(code, out var currency))
        {
            throw new EventUpcastException(fromType, "the first event of the stream has no supported currency.");
        }

        foreach (var (major, minor) in fields)
        {
            var amount = ReadDecimal(payload, major);
            var money = Money.FromMajor(amount, currency);
            if (money.IsFailure)
            {
                throw new EventUpcastException(fromType, $"'{major}' is not an exact {currency.Code} amount ({money.Error.Code}).");
            }

            payload.Remove(major);
            payload[minor] = money.Value.Minor;
        }

        payload["currency"] = currency.Code;
        return payload;
    }

    private decimal ReadDecimal(JsonObject payload, string field)
    {
        if (payload[field] is JsonValue node && node.GetValueKind() == JsonValueKind.Number && node.TryGetValue<decimal>(out var amount))
        {
            return amount;
        }

        throw new EventUpcastException(fromType, $"'{field}' is missing or is not a number.");
    }
}
