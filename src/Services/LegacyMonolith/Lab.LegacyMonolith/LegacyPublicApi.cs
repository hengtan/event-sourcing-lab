using System.Globalization;

namespace Lab.LegacyMonolith;

public sealed record StatementView(string AccountId, string Balance, string Currency, IReadOnlyList<EntryView> Entries);

public sealed record EntryView(string Id, string OccurredAt, string Amount, string Description);

public sealed record TransfersView(string AccountId, IReadOnlyList<TransferView> Transfers);

public sealed record TransferView(string Id, string From, string To, string Amount, string OccurredAt);

public sealed record TransferRequest(string? From, string? To, string? Amount, string? Description);

/// <summary>
/// The published contract the clients already depend on, rendered the way the monolith always did it: straight from the table
/// text, swapping the decimal comma for a point and the Brasilia wall clock for an ISO-8601 timestamp with its -03:00 offset.
/// </summary>
public static class LegacyPublicApi
{
    public const string TenantHeader = "X-Tenant-Id";

    public static StatementView Statement(string accountId, IReadOnlyList<TbMovimento> movimentos) =>
        new(accountId, PublicMoney(LegacyDatabase.Balance(movimentos)), "BRL", movimentos.Select(Entry).ToList());

    public static TransfersView Transfers(string accountId, IEnumerable<TbTransferencia> transferencias) =>
        new(accountId, transferencias.OrderBy(t => t.IdTransf, StringComparer.Ordinal).Select(Transfer).ToList());

    public static TransferView Transfer(TbTransferencia t) =>
        new(t.IdTransf, LegacyFormats.PublicAccountId(t.NrContaOrig), LegacyFormats.PublicAccountId(t.NrContaDest), t.Vl.Replace(',', '.'), IsoTimestamp(t.DtMov));

    public static bool TryLegacyAmount(string? text, out string legacy)
    {
        legacy = string.Empty;
        if (string.IsNullOrEmpty(text) || text.Length > 20)
        {
            return false;
        }

        var parts = text.Split('.');
        if (parts.Length > 2 || parts[0].Length == 0 || !parts[0].All(char.IsAsciiDigit)
            || (parts.Length == 2 && (parts[1].Length is 0 or > 2 || !parts[1].All(char.IsAsciiDigit))))
        {
            return false;
        }

        var fraction = parts.Length == 2 ? parts[1].PadRight(2, '0') : "00";
        var units = parts[0].TrimStart('0');
        legacy = (units.Length == 0 ? "0" : units) + "," + fraction;
        return true;
    }

    private static EntryView Entry(TbMovimento m) =>
        new(m.NrSeq.ToString(CultureInfo.InvariantCulture), IsoTimestamp(m.DtMov), (m.TpMov == "D" ? "-" : "") + m.VlMov.Replace(',', '.'), m.DsHistorico);

    private static string IsoTimestamp(string dtMov) =>
        DateTime.ParseExact(dtMov, LegacyFormats.DateFormat, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "-03:00";

    private static string PublicMoney(long cents)
    {
        var sign = cents < 0 ? "-" : "";
        var abs = Math.Abs(cents);
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs / 100}.{abs % 100:D2}");
    }
}
