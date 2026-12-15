using System.Globalization;
using Lab.Movements.Domain;

namespace Lab.Movements;

public sealed record StatementView(string AccountId, string Balance, string Currency, IReadOnlyList<EntryView> Entries);

public sealed record EntryView(string Id, string OccurredAt, string Amount, string Description);

public sealed record TransfersView(string AccountId, IReadOnlyList<TransferView> Transfers);

public sealed record TransferView(string Id, string From, string To, string Amount, string OccurredAt);

public sealed record TransferRequest(string? From, string? To, string? Amount, string? Description);

/// <summary>
/// The published contract the clients already use, rendered from the Movements model. The shape is frozen for the whole migration,
/// so the new service has to match the monolith byte for byte where it counts: amounts as text with two decimals and a point,
/// timestamps with the -03:00 offset the monolith always sent. Inside, money stays long minor units.
/// </summary>
public static class PublicContract
{
    public const string Currency = "BRL";
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    public static StatementView Statement(string accountId, IReadOnlyList<Movement> movements) =>
        new(accountId, Money(MovementsStore.Balance(movements)), Currency,
            movements.Select(m => new EntryView(m.Sequence.ToString(CultureInfo.InvariantCulture), Timestamp(m.OccurredAt), Money(m.AmountMinor), m.Description)).ToList());

    public static TransfersView Transfers(string accountId, IEnumerable<Transfer> transfers) =>
        new(accountId, transfers.Select(Transfer).ToList());

    public static TransferView Transfer(Transfer t) => new(t.TransferId, t.From, t.To, Money(t.AmountMinor), Timestamp(t.OccurredAt));

    public static string Money(long minor)
    {
        var magnitude = minor < 0 ? (ulong)(-(minor + 1)) + 1 : (ulong)minor;
        return string.Create(CultureInfo.InvariantCulture, $"{(minor < 0 ? "-" : "")}{magnitude / 100}.{magnitude % 100:D2}");
    }

    public static string Timestamp(DateTimeOffset instant) =>
        instant.ToOffset(Brasilia).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// The account id as the store keys it. The monolith pads whatever the client sends to ten digits, so "42", "042" and
    /// "0000000042" are the same account there, and the new service has to read them the same way to keep the contract.
    /// </summary>
    public static string CanonicalAccountId(string accountId)
    {
        if (accountId.Length is 0 or > 10 || !accountId.All(char.IsAsciiDigit))
        {
            return accountId;
        }

        var trimmed = accountId.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>Reads "12", "12.3" or "12.34" into minor units. Signs, exponents, separators and a third decimal are refused.</summary>
    public static bool TryParseMoney(string? text, out long minor)
    {
        minor = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 20)
        {
            return false;
        }

        var point = text.IndexOf('.', StringComparison.Ordinal);
        var units = point < 0 ? text : text[..point];
        var fraction = point < 0 ? "" : text[(point + 1)..];
        if (units.Length == 0 || !units.All(char.IsAsciiDigit) || (point >= 0 && fraction.Length is 0 or > 2) || !fraction.All(char.IsAsciiDigit))
        {
            return false;
        }

        if (!long.TryParse(units, NumberStyles.None, CultureInfo.InvariantCulture, out var whole))
        {
            return false;
        }

        var cents = fraction.Length == 0 ? 0 : int.Parse(fraction.PadRight(2, '0'), NumberStyles.None, CultureInfo.InvariantCulture);
        try
        {
            minor = checked(whole * 100 + cents);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }
}
