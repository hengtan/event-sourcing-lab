using Lab.Banking;

namespace Lab.BuildingBlocks.Tests;

public class WebhookSignatureTests
{
    private const string Secret = "whsec_test";
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Body = """{"eventId":"evt_1","type":"transfer.settled"}""";

    [Fact]
    public void A_signature_verifies()
    {
        WebhookSignature.Verify(Secret, WebhookSignature.Sign(Secret, Now, Body), Body, Now).ShouldBeTrue();
    }

    [Fact]
    public void A_changed_body_is_refused()
    {
        WebhookSignature.Verify(Secret, WebhookSignature.Sign(Secret, Now, Body), Body.Replace("settled", "failed"), Now).ShouldBeFalse();
    }

    [Fact]
    public void Another_secret_is_refused()
    {
        WebhookSignature.Verify("other", WebhookSignature.Sign(Secret, Now, Body), Body, Now).ShouldBeFalse();
    }

    [Fact]
    public void An_old_webhook_cannot_be_replayed()
    {
        var header = WebhookSignature.Sign(Secret, Now, Body);

        WebhookSignature.Verify(Secret, header, Body, Now.AddMinutes(6)).ShouldBeFalse();
        WebhookSignature.Verify(Secret, header, Body, Now.AddMinutes(4)).ShouldBeTrue();
    }

    [Fact]
    public void The_timestamp_is_part_of_what_is_signed()
    {
        var header = WebhookSignature.Sign(Secret, Now, Body);
        var forged = header.Replace($"t={Now.ToUnixTimeSeconds()}", $"t={Now.AddMinutes(1).ToUnixTimeSeconds()}");

        WebhookSignature.Verify(Secret, forged, Body, Now).ShouldBeFalse();
    }

    [Fact]
    public void During_a_rotation_either_secret_signs()
    {
        var old = WebhookSignature.Sign("old", Now, Body);
        var fresh = WebhookSignature.Sign(Secret, Now, Body);
        var both = old + "," + fresh.Split(',')[1];

        WebhookSignature.Verify(Secret, both, Body, Now).ShouldBeTrue();
        WebhookSignature.Verify("old", both, Body, Now).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=abc,v1=00")]
    [InlineData("v1=00")]
    [InlineData("t=1")]
    public void Malformed_headers_are_refused(string? header)
    {
        WebhookSignature.Verify(Secret, header, Body, Now).ShouldBeFalse();
    }

    [Fact]
    public void An_empty_secret_never_verifies()
    {
        WebhookSignature.Verify("", WebhookSignature.Sign("", Now, Body), Body, Now).ShouldBeFalse();
    }
}
