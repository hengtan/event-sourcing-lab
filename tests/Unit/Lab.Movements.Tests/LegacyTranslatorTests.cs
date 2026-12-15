using Lab.Movements.LegacyAcl;

namespace Lab.Movements.Tests;

public sealed class LegacyTranslatorTests
{
    [Theory]
    [InlineData("1234,56", 123456)]
    [InlineData("0,05", 5)]
    [InlineData("0,00", 0)]
    [InlineData("92233720368547758,07", long.MaxValue)]
    public void Legacy_amounts_become_long_minor_units(string text, long minor)
    {
        LegacyTranslator.Amount(text).ShouldBe(minor);
    }

    [Theory]
    [InlineData("1234.56")]
    [InlineData("12,3")]
    [InlineData("12,345")]
    [InlineData(",50")]
    [InlineData("-1,00")]
    [InlineData("1.234,56")]
    [InlineData("92233720368547758,08")]
    [InlineData("")]
    public void An_amount_the_layer_cannot_read_is_refused_instead_of_guessed(string text)
    {
        Should.Throw<LegacyTranslationException>(() => LegacyTranslator.Amount(text));
    }

    [Fact]
    public void A_debit_becomes_a_negative_movement_with_a_utc_instant_and_the_public_account_id()
    {
        var movement = LegacyTranslator.ToMovement(new LegacyMovimento(7, "acme", "0000000042", "15/12/2026 10:30:00", "D", "12,34", "ALUGUEL", "TR00000001"));

        movement.Sequence.ShouldBe(7);
        movement.TenantId.ShouldBe("acme");
        movement.AccountId.ShouldBe("42");
        movement.AmountMinor.ShouldBe(-1234);
        movement.OccurredAt.ShouldBe(new DateTimeOffset(2026, 12, 15, 13, 30, 0, TimeSpan.Zero));
        movement.OccurredAt.Offset.ShouldBe(TimeSpan.Zero);
        movement.TransferId.ShouldBe("TR00000001");
    }

    [Fact]
    public void A_credit_stays_positive()
    {
        LegacyTranslator.ToMovement(new LegacyMovimento(1, "acme", "0000000042", "01/01/2026 00:00:00", "C", "1500,00", "DEPOSITO", null))
            .AmountMinor.ShouldBe(150_000);
    }

    [Theory]
    [InlineData("X")]
    [InlineData("c")]
    [InlineData("")]
    public void An_unknown_movement_type_is_refused(string type)
    {
        Should.Throw<LegacyTranslationException>(() =>
            LegacyTranslator.ToMovement(new LegacyMovimento(1, "acme", "0000000042", "01/01/2026 00:00:00", type, "1,00", "X", null)));
    }

    [Theory]
    [InlineData("2026-12-15T10:30:00")]
    [InlineData("15/12/2026")]
    [InlineData("31/02/2026 10:00:00")]
    public void A_timestamp_out_of_the_legacy_format_is_refused(string text)
    {
        Should.Throw<LegacyTranslationException>(() => LegacyTranslator.Instant(text));
    }

    [Theory]
    [InlineData("0000000042", "42")]
    [InlineData("0000000000", "0")]
    [InlineData("1234567890", "1234567890")]
    public void Padded_account_numbers_become_public_ids(string nrConta, string id)
    {
        LegacyTranslator.AccountId(nrConta).ShouldBe(id);
        LegacyTranslator.AccountNumber(id).ShouldBe(nrConta);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("00000000042")]
    [InlineData("00000000ab")]
    public void An_account_number_that_is_not_ten_digits_is_refused(string nrConta)
    {
        Should.Throw<LegacyTranslationException>(() => LegacyTranslator.AccountId(nrConta));
    }

    [Fact]
    public void A_row_without_a_tenant_is_refused()
    {
        Should.Throw<LegacyTranslationException>(() => LegacyTranslator.ToAccount(new LegacyConta(" ", "0000000042", "ANA")));
    }

    [Fact]
    public void A_transfer_write_is_translated_back_into_the_legacy_request()
    {
        var pedido = LegacyTranslator.ToLegacyRequest("acme", "42", "43", 1205, "ALUGUEL", "key-1");

        pedido.ShouldBe(new LegacyPedidoTransferencia("acme", "0000000042", "0000000043", "12,05", "ALUGUEL", "key-1"));
        Should.Throw<LegacyTranslationException>(() => LegacyTranslator.ToLegacyRequest("acme", "4a", "43", 1, null, "k"));
        Should.Throw<ArgumentOutOfRangeException>(() => LegacyTranslator.ToLegacyRequest("acme", "42", "43", 0, null, "k"));
    }
}
