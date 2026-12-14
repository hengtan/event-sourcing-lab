using System.Text;
using Lab.Transfers.Host;
using Microsoft.Extensions.Configuration;

namespace Lab.Transfers.Tests;

public sealed class ReceiptCodesTests
{
    private static readonly ReceiptCodes Codes = new(Encoding.UTF8.GetBytes(new string('k', 32)));

    [Fact]
    public void The_same_tenant_and_sequence_always_give_the_same_code()
    {
        var other = new ReceiptCodes(Encoding.UTF8.GetBytes(new string('k', 32)));

        Codes.Encode("default", 42).ShouldBe(other.Encode("default", 42));
        Codes.Encode("UK", 7).ShouldBe(Codes.Encode("uk", 7));
    }

    [Fact]
    public void A_code_is_short_prefixed_and_well_formed()
    {
        for (var sequence = 1L; sequence <= 2_000; sequence++)
        {
            var code = Codes.Encode("default", sequence);
            code.ShouldStartWith(ReceiptCodes.Prefix);
            code.Length.ShouldBeInRange(ReceiptCodes.Prefix.Length + ReceiptCodes.SqidLength, ReceiptCodes.Prefix.Length + ReceiptCodes.SqidLength + 4);
            ReceiptCodes.IsWellFormed(code).ShouldBeTrue(code);
        }

        Codes.Encode("default", ReceiptCodes.MaxSequence).Length.ShouldBeLessThanOrEqualTo(ReceiptCodes.Prefix.Length + ReceiptCodes.SqidLength + 4);
    }

    [Fact]
    public void Sequences_of_one_tenant_never_share_a_code()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var sequence = 1L; sequence <= 100_000; sequence++)
        {
            seen.Add(Codes.Encode("default", sequence)).ShouldBeTrue($"sequence {sequence} repeated a code");
        }
    }

    [Fact]
    public void Consecutive_codes_do_not_look_sequential()
    {
        var codes = Enumerable.Range(1, 1_000).Select(i => Codes.Encode("default", i)[ReceiptCodes.Prefix.Length..]).ToList();

        codes.ShouldNotBe(codes.Order(StringComparer.Ordinal).ToList());
        var sharedPrefix = codes.Zip(codes.Skip(1), (a, b) => a.Zip(b).TakeWhile(p => p.First == p.Second).Count()).Average();
        sharedPrefix.ShouldBeLessThan(0.5);
        var sameLast = codes.Zip(codes.Skip(1), (a, b) => a[..^1] == b[..^1]).Count(same => same);
        sameLast.ShouldBe(0);
    }

    [Fact]
    public void The_same_sequence_in_two_tenants_gives_unrelated_codes()
    {
        var mine = Enumerable.Range(1, 1_000).Select(i => Codes.Encode("default", i)).ToHashSet(StringComparer.Ordinal);
        var theirs = Enumerable.Range(1, 1_000).Select(i => Codes.Encode("uk", i)).ToList();

        theirs.Count(mine.Contains).ShouldBe(0);
        Codes.Encode("default", 1).ShouldNotBe(Codes.Encode("uk", 1));
    }

    [Fact]
    public void Another_key_gives_other_codes_for_the_same_tenant_and_sequence()
    {
        var other = new ReceiptCodes(Encoding.UTF8.GetBytes(new string('z', 32)));

        Enumerable.Range(1, 200).Count(i => Codes.Encode("default", i) == other.Encode("default", i)).ShouldBe(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("TRF-")]
    [InlineData("TRF-abc")]
    [InlineData("trf-abcdefgh")]
    [InlineData("TRF-abcd-fgh")]
    [InlineData("TRF-abcdefgh'--")]
    [InlineData("TRF-abcdefghijklmnop")]
    public void Malformed_codes_are_refused_before_any_lookup(string? code)
    {
        ReceiptCodes.IsWellFormed(code).ShouldBeFalse();
    }

    [Fact]
    public void Sequences_outside_the_domain_and_short_keys_are_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Codes.Encode("default", 0));
        Should.Throw<ArgumentOutOfRangeException>(() => Codes.Encode("default", ReceiptCodes.MaxSequence + 1));
        Should.Throw<ArgumentException>(() => new ReceiptCodes(new byte[16]));
        Should.Throw<InvalidOperationException>(() =>
            ReceiptCodes.KeyFrom(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Transfers:Receipts:CodeKey"] = "short" }).Build()));
    }

    [Fact]
    public void Replicas_that_share_the_auth_key_agree_on_the_codes()
    {
        IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SigningKey"] = new string('a', 48) }).Build();

        new ReceiptCodes(ReceiptCodes.KeyFrom(Config())).Encode("default", 9).ShouldBe(new ReceiptCodes(ReceiptCodes.KeyFrom(Config())).Encode("default", 9));
    }
}
