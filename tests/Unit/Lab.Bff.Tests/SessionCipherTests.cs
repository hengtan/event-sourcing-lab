using Lab.Bff;

namespace Lab.Bff.Tests;

public sealed class SessionCipherTests
{
    private readonly SessionCipher _cipher = new(FakeIdentity.Key);

    [Fact]
    public void A_sealed_value_opens_for_the_same_session_and_never_contains_the_plaintext()
    {
        var sealedText = _cipher.Seal("bearer-token-value", "session-a");

        sealedText.ShouldNotContain("bearer-token-value");
        _cipher.Open(sealedText, "session-a").ShouldBe("bearer-token-value");
    }

    [Fact]
    public void Two_seals_of_the_same_value_differ_because_every_seal_has_its_own_nonce()
    {
        _cipher.Seal("same", "s").ShouldNotBe(_cipher.Seal("same", "s"));
    }

    [Fact]
    public void A_sealed_value_copied_to_another_session_does_not_open()
    {
        var sealedText = _cipher.Seal("secret", "session-a");

        _cipher.Open(sealedText, "session-b").ShouldBeNull();
    }

    [Fact]
    public void A_tampered_value_does_not_open()
    {
        var bytes = Convert.FromBase64String(_cipher.Seal("secret", "s"));
        bytes[^1] ^= 0x01;

        _cipher.Open(Convert.ToBase64String(bytes), "s").ShouldBeNull();
        _cipher.Open("not base64 at all", "s").ShouldBeNull();
        _cipher.Open("AAAA", "s").ShouldBeNull();
    }

    [Fact]
    public void Another_key_cannot_open_what_this_key_sealed()
    {
        var other = new SessionCipher("another-session-key-0123456789abcdefghij");

        other.Open(_cipher.Seal("secret", "s"), "s").ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too short")]
    [InlineData("0123456789012345678901234567890")]
    public void A_missing_or_short_key_refuses_to_start(string key)
    {
        Should.Throw<InvalidOperationException>(() => new SessionCipher(key)).Message.ShouldContain("Bff:SessionKey");
    }

    [Fact]
    public void A_key_of_exactly_32_bytes_is_accepted()
    {
        Should.NotThrow(() => new SessionCipher(new string('k', 32)));
    }
}
