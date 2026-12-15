using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public class MoneyTests
{
    private static Money Brl(long minor) => Money.Of(minor, Currency.BRL);

    [Theory]
    [InlineData("BRL", 2)]
    [InlineData("USD", 2)]
    [InlineData("GBP", 2)]
    [InlineData("EUR", 2)]
    [InlineData("JPY", 0)]
    [InlineData("CLP", 0)]
    [InlineData("KWD", 3)]
    [InlineData("CLF", 4)]
    public void Each_currency_carries_its_iso_exponent(string code, int exponent)
    {
        var currency = Currency.From(code);

        currency.Exponent.ShouldBe(exponent);
        currency.MinorPerMajor.ShouldBe((long)Math.Pow(10, exponent));
    }

    [Theory]
    [InlineData("brl")]
    [InlineData("XYZ")]
    [InlineData("BR")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unknown_or_badly_written_code_is_not_a_currency(string? code)
    {
        Currency.TryFrom(code, out _).ShouldBeFalse();
        Currency.Parse(code).Error.ShouldBe(MoneyErrors.UnknownCurrency);
        Money.FromMajor(1m, code).Error.ShouldBe(MoneyErrors.UnknownCurrency);
    }

    [Fact]
    public void Addition_subtraction_negation_and_multiplication_are_exact_in_minor_units()
    {
        (Brl(1050) + Brl(250)).ShouldBe(Brl(1300));
        (Brl(1050) - Brl(2000)).ShouldBe(Brl(-950));
        (-Brl(1050)).ShouldBe(Brl(-1050));
        (Brl(333) * 3).ShouldBe(Brl(999));
        Money.Sum([Brl(1), Brl(2), Brl(3)], Currency.BRL).ShouldBe(Brl(6));
        Money.Sum([], Currency.BRL).ShouldBe(Money.Zero(Currency.BRL));
    }

    [Fact]
    public void Two_currencies_never_combine()
    {
        var brl = Brl(100);
        var usd = Money.Of(100, Currency.USD);

        Should.Throw<CurrencyMismatchException>(() => brl + usd);
        Should.Throw<CurrencyMismatchException>(() => brl - usd);
        Should.Throw<CurrencyMismatchException>(() => brl < usd);
        Should.Throw<CurrencyMismatchException>(() => brl.TryAdd(usd, out _));
        Should.Throw<CurrencyMismatchException>(() => Money.Sum([brl, usd], Currency.BRL));
        brl.ShouldNotBe(usd);
    }

    [Fact]
    public void Overflow_throws_instead_of_wrapping()
    {
        Should.Throw<OverflowException>(() => Brl(long.MaxValue) + Brl(1));
        Should.Throw<OverflowException>(() => Brl(long.MinValue) - Brl(1));
        Should.Throw<OverflowException>(() => -Brl(long.MinValue));
        Should.Throw<OverflowException>(() => Brl(long.MaxValue / 2 + 1) * 2);
        Brl(long.MaxValue).TryAdd(Brl(1), out var unchanged).ShouldBeFalse();
        unchanged.ShouldBe(Brl(long.MaxValue));
        Brl(long.MaxValue - 1).TryAdd(Brl(1), out var sum).ShouldBeTrue();
        sum.ShouldBe(Brl(long.MaxValue));
    }

    [Fact]
    public void Comparison_follows_the_amount()
    {
        (Brl(1) < Brl(2)).ShouldBeTrue();
        (Brl(2) >= Brl(2)).ShouldBeTrue();
        (Brl(-1) > Brl(0)).ShouldBeFalse();
        Brl(-5).IsNegative.ShouldBeTrue();
        Brl(0).IsZero.ShouldBeTrue();
        Brl(5).IsPositive.ShouldBeTrue();
    }

    [Theory]
    [InlineData("10.5", "BRL", 1050)]
    [InlineData("10.50", "BRL", 1050)]
    [InlineData("0.01", "BRL", 1)]
    [InlineData("-0.01", "BRL", -1)]
    [InlineData("1500", "JPY", 1500)]
    [InlineData("1500.0", "JPY", 1500)]
    [InlineData("1.234", "KWD", 1234)]
    public void Major_units_convert_exactly_when_the_decimals_fit(string major, string code, long minor) =>
        Money.FromMajor(decimal.Parse(major, System.Globalization.CultureInfo.InvariantCulture), code).Value.Minor.ShouldBe(minor);

    [Theory]
    [InlineData("0.001", "BRL")]
    [InlineData("10.005", "USD")]
    [InlineData("1.5", "JPY")]
    [InlineData("1.2345", "KWD")]
    public void Major_units_with_more_decimals_than_the_currency_are_refused_not_rounded(string major, string code) =>
        Money.FromMajor(decimal.Parse(major, System.Globalization.CultureInfo.InvariantCulture), code).Error.ShouldBe(MoneyErrors.TooManyDecimals);

    [Fact]
    public void A_major_amount_beyond_the_minor_unit_range_is_out_of_range()
    {
        Money.FromMajor(92_233_720_368_547_758.07m, Currency.BRL).Value.Minor.ShouldBe(long.MaxValue);
        Money.FromMajor(92_233_720_368_547_758.08m, Currency.BRL).Error.ShouldBe(MoneyErrors.OutOfRange);
        Money.FromMajor(-92_233_720_368_547_758.08m, Currency.BRL).Value.Minor.ShouldBe(long.MinValue);
        Money.FromMajor(decimal.MaxValue, Currency.BRL).Error.ShouldBe(MoneyErrors.OutOfRange);
        Money.FromMajor(decimal.MinValue, Currency.JPY).Error.ShouldBe(MoneyErrors.OutOfRange);
    }

    [Theory]
    [InlineData("10.005", MidpointRounding.ToEven, 1000)]
    [InlineData("10.015", MidpointRounding.ToEven, 1002)]
    [InlineData("10.005", MidpointRounding.AwayFromZero, 1001)]
    [InlineData("-10.005", MidpointRounding.AwayFromZero, -1001)]
    [InlineData("10.009", MidpointRounding.ToZero, 1000)]
    [InlineData("-10.009", MidpointRounding.ToNegativeInfinity, -1001)]
    public void Rounding_happens_only_when_a_mode_is_asked_for(string major, MidpointRounding mode, long minor) =>
        Money.FromMajor(decimal.Parse(major, System.Globalization.CultureInfo.InvariantCulture), Currency.BRL, mode).Value.Minor.ShouldBe(minor);

    [Theory]
    [InlineData(1050, "BRL", "10.50", 10.5)]
    [InlineData(-1, "BRL", "-0.01", -0.01)]
    [InlineData(0, "USD", "0.00", 0)]
    [InlineData(1500, "JPY", "1500", 1500)]
    [InlineData(1, "KWD", "0.001", 0.001)]
    public void Formatting_writes_exactly_the_currency_decimals(long minor, string code, string text, double major)
    {
        var money = Money.Of(minor, Currency.From(code));

        money.Format().ShouldBe(text);
        money.ToMajor().ShouldBe((decimal)major);
        money.ToString().ShouldBe($"{code} {text}");
        Money.Parse(money.Format(), money.Currency).Value.ShouldBe(money);
    }

    [Theory]
    [InlineData(1050, "BRL", "10.50")]
    [InlineData(298000, "GBP", "2980.00")]
    [InlineData(-1, "BRL", "-0.01")]
    [InlineData(1500, "JPY", "1500")]
    [InlineData(125, "KWD", "0.125")]
    [InlineData(long.MinValue, "BRL", "-92233720368547758.08")]
    public void Major_units_keep_the_currency_scale_so_the_decimal_prints_like_the_amount_it_came_from(long minor, string code, string text) =>
        Money.Of(minor, Currency.From(code)).ToMajor().ToString(System.Globalization.CultureInfo.InvariantCulture).ShouldBe(text);

    [Fact]
    public void Formatting_and_parsing_round_trip_at_the_extremes()
    {
        foreach (var currency in new[] { Currency.BRL, Currency.JPY, Currency.From("KWD") })
        {
            foreach (var minor in new[] { long.MaxValue, long.MinValue, 0L, 1L, -1L })
            {
                var money = Money.Of(minor, currency);
                Money.Parse(money.Format(), currency).Value.ShouldBe(money);
                Money.FromMajor(money.ToMajor(), currency).Value.ShouldBe(money);
            }
        }
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("007.10", 710)]
    [InlineData("-12.3", -1230)]
    [InlineData("1.2300000", 123)]
    [InlineData("92233720368547758.07", long.MaxValue)]
    [InlineData("-92233720368547758.08", long.MinValue)]
    public void Parsing_reads_plain_invariant_text(string text, long minor) =>
        Money.Parse(text, Currency.BRL).Value.Minor.ShouldBe(minor);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1.00")]
    [InlineData("1.00 ")]
    [InlineData("+1.00")]
    [InlineData("--1")]
    [InlineData("-")]
    [InlineData(".5")]
    [InlineData("5.")]
    [InlineData("1,00")]
    [InlineData("1,000.00")]
    [InlineData("1e3")]
    [InlineData("1.0.0")]
    [InlineData("NaN")]
    [InlineData("١٢")]
    public void Parsing_refuses_anything_but_plain_digits(string? text) =>
        Money.Parse(text, Currency.BRL).Error.ShouldBe(MoneyErrors.InvalidFormat);

    [Theory]
    [InlineData("0.001", "BRL")]
    [InlineData("-0.009", "BRL")]
    [InlineData("1.5", "JPY")]
    [InlineData("1.0000000000000000000000000001", "BRL")]
    public void Parsing_refuses_more_decimals_than_the_currency_allows(string text, string code) =>
        Money.Parse(text, Currency.From(code)).Error.ShouldBe(MoneyErrors.TooManyDecimals);

    [Theory]
    [InlineData("92233720368547758.08")]
    [InlineData("-92233720368547758.09")]
    [InlineData("99999999999999999999999999999999")]
    [InlineData("100000000000000000000")]
    public void Parsing_refuses_values_beyond_the_minor_unit_range(string text) =>
        Money.Parse(text, Currency.BRL).Error.ShouldBe(MoneyErrors.OutOfRange);

    [Fact]
    public void Basis_points_truncate_toward_zero_without_overflowing_in_the_middle()
    {
        Brl(10_000).ApplyBasisPoints(150).ShouldBe(Brl(150));
        Brl(999).ApplyBasisPoints(150).ShouldBe(Brl(14));
        Brl(-999).ApplyBasisPoints(150).ShouldBe(Brl(-14));
        Money.ApplyBasisPoints(long.MaxValue, 2_000).ShouldBe(long.MaxValue / 5);
        Should.Throw<OverflowException>(() => Money.ApplyBasisPoints(long.MaxValue, 20_000));
    }

    [Fact]
    public void Splitting_in_equal_parts_gives_the_extra_units_to_the_first_parts()
    {
        Brl(100).Allocate(3).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 34L, 33L, 33L });
        Brl(-100).Allocate(3).Select(m => m.Minor).ToArray().ShouldBe(new long[] { -34L, -33L, -33L });
        Brl(2).Allocate(5).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 1L, 1L, 0L, 0L, 0L });
        Brl(0).Allocate(2).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 0L, 0L });
    }

    [Fact]
    public void Splitting_by_ratios_gives_the_leftover_to_the_largest_remainders()
    {
        Brl(5).Allocate([3L, 7L]).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 2L, 3L });
        Brl(100).Allocate([1L, 1L, 1L, 0L]).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 34L, 33L, 33L, 0L });
        Brl(1000).Allocate([50L, 30L, 20L]).Select(m => m.Minor).ToArray().ShouldBe(new long[] { 500L, 300L, 200L });
        Brl(long.MaxValue).Allocate([1L, 1L]).Sum(m => (decimal)m.Minor).ShouldBe(long.MaxValue);
        Brl(long.MinValue).Allocate([long.MaxValue, long.MaxValue]).Sum(m => (decimal)m.Minor).ShouldBe(long.MinValue);
    }

    [Fact]
    public void Splitting_refuses_ratios_that_mean_nothing()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Brl(100).Allocate(0));
        Should.Throw<ArgumentException>(() => Brl(100).Allocate(Array.Empty<long>()));
        Should.Throw<ArgumentException>(() => Brl(100).Allocate([0L, 0L]));
        Should.Throw<ArgumentException>(() => Brl(100).Allocate([1L, -1L]));
    }

    [Fact]
    public void Splitting_never_loses_or_invents_a_unit_and_is_deterministic_over_many_random_cases()
    {
        var random = new Random(4217);
        for (var run = 0; run < 5_000; run++)
        {
            var total = Brl(run % 7 == 0 ? random.NextInt64(long.MinValue, long.MaxValue) : random.NextInt64(-1_000_000, 1_000_000));
            var ratios = Enumerable.Range(0, random.Next(1, 12)).Select(_ => random.NextInt64(0, run % 5 == 0 ? long.MaxValue / 16 : 100)).ToArray();
            if (ratios.All(r => r == 0))
            {
                ratios[0] = 1;
            }

            var parts = total.Allocate(ratios);

            parts.Count.ShouldBe(ratios.Length);
            parts.Sum(p => (decimal)p.Minor).ShouldBe(total.Minor, $"run {run}");
            parts.ShouldAllBe(p => p.Currency == Currency.BRL);
            parts.ShouldAllBe(p => total.Minor >= 0 ? p.Minor >= 0 : p.Minor <= 0);
            Int128 sumOfRatios = ratios.Aggregate(Int128.Zero, (sum, r) => sum + r);
            for (var i = 0; i < ratios.Length; i++)
            {
                var distance = Int128.Abs((Int128)parts[i].Minor * sumOfRatios - (Int128)total.Minor * ratios[i]);
                (distance < sumOfRatios).ShouldBeTrue($"run {run} part {i}");
            }

            total.Allocate(ratios).ShouldBe(parts);

            var n = random.Next(1, 50);
            Money.Sum(total.Allocate(n), Currency.BRL).ShouldBe(total);
        }
    }
}
