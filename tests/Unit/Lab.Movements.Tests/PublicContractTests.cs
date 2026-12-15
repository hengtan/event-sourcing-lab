using Lab.Movements.Domain;

namespace Lab.Movements.Tests;

public sealed class PublicContractTests
{
    [Theory]
    [InlineData(123456, "1234.56")]
    [InlineData(5, "0.05")]
    [InlineData(0, "0.00")]
    [InlineData(-1234, "-12.34")]
    [InlineData(long.MinValue, "-92233720368547758.08")]
    [InlineData(long.MaxValue, "92233720368547758.07")]
    public void Money_is_rendered_as_text_with_two_decimals(long minor, string text)
    {
        PublicContract.Money(minor).ShouldBe(text);
    }

    [Theory]
    [InlineData("12", 1200)]
    [InlineData("12.3", 1230)]
    [InlineData("12.34", 1234)]
    [InlineData("0.01", 1)]
    [InlineData("007.50", 750)]
    public void Amounts_are_parsed_into_minor_units(string text, long minor)
    {
        PublicContract.TryParseMoney(text, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(minor);
    }

    [Theory]
    [InlineData("12.345")]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData("12,34")]
    [InlineData("12.")]
    [InlineData(".5")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("92233720368547758.08")]
    public void Malformed_amounts_are_refused(string? text)
    {
        PublicContract.TryParseMoney(text, out _).ShouldBeFalse();
    }

    [Fact]
    public void Timestamps_keep_the_offset_the_monolith_always_sent()
    {
        PublicContract.Timestamp(new DateTimeOffset(2026, 12, 15, 13, 30, 0, TimeSpan.Zero)).ShouldBe("2026-12-15T10:30:00-03:00");
    }

    [Fact]
    public void A_statement_sums_signed_movements_into_the_balance()
    {
        var at = new DateTimeOffset(2026, 1, 1, 3, 0, 0, TimeSpan.Zero);
        var view = PublicContract.Statement("42",
        [
            new Movement(1, "acme", "42", at, 150_000, "DEPOSITO", null),
            new Movement(3, "acme", "42", at, -1234, "ALUGUEL", "TR00000001"),
        ]);

        view.Balance.ShouldBe("1487.66");
        view.Currency.ShouldBe("BRL");
        view.Entries.Select(e => e.Id).ShouldBe(["1", "3"]);
        view.Entries[1].Amount.ShouldBe("-12.34");
        view.Entries[0].OccurredAt.ShouldBe("2026-01-01T00:00:00-03:00");
    }
}
