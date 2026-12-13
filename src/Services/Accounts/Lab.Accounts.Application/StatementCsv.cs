using System.Globalization;
using System.Text;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

public sealed record StatementCsvFile(byte[] Content, int Rows);

/// <summary>
/// Builds the CSV of a statement range (RFC 4180, CRLF, UTF-8 without BOM). Amounts go through <see cref="Money"/>, so they carry exactly
/// the currency's number of decimals and never a rounded value. Every text cell is neutralised against formula injection: a cell that a
/// spreadsheet would evaluate (it starts with =, +, -, @, a tab, a carriage return or a line feed) gets a leading apostrophe. Amounts are
/// written by this code, never taken from the caller, so a negative amount stays a number.
/// </summary>
public static class StatementCsv
{
    public static readonly IReadOnlyList<string> Header =
    [
        "occurred_at", "entry_id", "kind", "event_type", "reference", "merchant", "counterparty_account_id", "amount", "balance_after", "currency",
    ];

    private static readonly char[] Triggers = ['=', '+', '-', '@', '\t', '\r', '\n', '＝', '＋', '－', '＠'];

    private static readonly char[] NeedsQuotes = [',', '"', '\r', '\n'];

    /// <summary>The lines of the statement whose instant falls in [from, until), in statement order.</summary>
    public static IEnumerable<StatementLine> InRange(AccountReadModel model, DateTimeOffset from, DateTimeOffset until) =>
        model.Statement.Where(l => l.At >= from && l.At < until);

    public static StatementCsvFile Build(AccountReadModel model, DateTimeOffset from, DateTimeOffset until)
    {
        var currency = Currency.From(model.Currency);
        var accountId = Guid.Parse(model.Id);
        var balance = Money.Zero(currency);
        var text = new StringBuilder();
        text.Append(string.Join(',', Header)).Append("\r\n");
        var rows = 0;
        for (var i = 0; i < model.Statement.Length; i++)
        {
            var line = model.Statement[i];
            var amount = Exact(line.Amount, currency);
            balance += amount;
            if (line.At < from || line.At >= until)
            {
                continue;
            }

            rows++;
            var id = line.Revision is { } r ? JournalProjector.IdOf(accountId, r) : $"{accountId}:legacy-{i:D6}";
            text.Append(Cell(line.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))).Append(',')
                .Append(Cell(id)).Append(',')
                .Append(Cell(line.Kind)).Append(',')
                .Append(Cell(line.EventType)).Append(',')
                .Append(Cell(line.Reference)).Append(',')
                .Append(Cell(line.Merchant)).Append(',')
                .Append(Cell(line.CounterpartyAccountId?.ToString())).Append(',')
                .Append(amount.Format()).Append(',')
                .Append(balance.Format()).Append(',')
                .Append(Cell(currency.Code)).Append("\r\n");
        }

        return new StatementCsvFile(new UTF8Encoding(false).GetBytes(text.ToString()), rows);
    }

    /// <summary>One text cell: neutralised if a spreadsheet would read it as a formula, then quoted if it holds a separator, a quote or a line break.</summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var safe = Array.IndexOf(Triggers, value[0]) >= 0 ? "'" + value : value;
        return safe.IndexOfAny(NeedsQuotes) >= 0 ? "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : safe;
    }

    private static Money Exact(decimal major, Currency currency)
    {
        var money = Money.FromMajor(major, currency);
        return money.IsSuccess
            ? money.Value
            : throw new InvalidOperationException($"A statement amount does not fit {currency.Code}: {money.Error.Code}.");
    }
}
