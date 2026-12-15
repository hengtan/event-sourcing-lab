using System.Globalization;
using Lab.Movements.Domain;

namespace Lab.Movements.LegacyAcl;

public sealed class LegacyTranslationException(string message) : Exception(message);

/// <summary>
/// The anti-corruption layer between the monolith's tables and the Movements model. It turns the decimal-comma text amount plus the
/// C/D flag into signed long minor units, the Brasilia wall-clock text into an instant, and the zero-padded account number into the
/// public id, and it refuses a row it cannot read instead of guessing. Nothing in the domain knows the legacy names.
/// </summary>
public static class LegacyTranslator
{
    private const string LegacyDateFormat = "dd/MM/yyyy HH:mm:ss";
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    public static Account ToAccount(LegacyConta row) => new(Tenant(row.CdEmpresa), AccountId(row.NrConta), row.NmTitular);

    public static Movement ToMovement(LegacyMovimento row)
    {
        var amount = Amount(row.VlMov);
        var signed = row.TpMov switch
        {
            "C" => amount,
            "D" => -amount,
            _ => throw new LegacyTranslationException($"Movement {row.NrSeq} has an unknown type."),
        };
        return new Movement(row.NrSeq, Tenant(row.CdEmpresa), AccountId(row.NrConta), Instant(row.DtMov), signed, row.DsHistorico, row.IdTransf);
    }

    public static Transfer ToTransfer(LegacyTransferencia row) =>
        new(row.IdTransf, Tenant(row.CdEmpresa), AccountId(row.NrContaOrig), AccountId(row.NrContaDest), Amount(row.Vl), Instant(row.DtMov), row.ChIdemp);

    public static LegacyPedidoTransferencia ToLegacyRequest(string tenant, string from, string to, long amountMinor, string? description, string idempotencyKey)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amountMinor);
        return new LegacyPedidoTransferencia(tenant, AccountNumber(from), AccountNumber(to),
            string.Create(CultureInfo.InvariantCulture, $"{amountMinor / 100},{amountMinor % 100:D2}"), description, idempotencyKey);
    }

    public static long Amount(string text)
    {
        var comma = text.IndexOf(',', StringComparison.Ordinal);
        if (comma <= 0 || text.Length - comma - 1 != 2
            || !long.TryParse(text.AsSpan(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out var units)
            || !long.TryParse(text.AsSpan(comma + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var fraction))
        {
            throw new LegacyTranslationException("A legacy amount is not in the 0000,00 format.");
        }

        try
        {
            return checked(units * 100 + fraction);
        }
        catch (OverflowException)
        {
            throw new LegacyTranslationException("A legacy amount does not fit in long minor units.");
        }
    }

    public static DateTimeOffset Instant(string text) =>
        DateTime.TryParseExact(text, LegacyDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallClock)
            ? new DateTimeOffset(wallClock, Brasilia).ToUniversalTime()
            : throw new LegacyTranslationException("A legacy timestamp is not in the dd/MM/yyyy HH:mm:ss format.");

    public static string AccountId(string nrConta)
    {
        if (nrConta.Length != 10 || !nrConta.All(char.IsAsciiDigit))
        {
            throw new LegacyTranslationException("A legacy account number is not ten digits.");
        }

        var trimmed = nrConta.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    public static string AccountNumber(string accountId) =>
        accountId.Length is > 0 and <= 10 && accountId.All(char.IsAsciiDigit)
            ? accountId.PadLeft(10, '0')
            : throw new LegacyTranslationException("An account id does not fit the legacy ten-digit number.");

    private static string Tenant(string cdEmpresa) =>
        string.IsNullOrWhiteSpace(cdEmpresa) ? throw new LegacyTranslationException("A legacy row has no tenant.") : cdEmpresa;
}
