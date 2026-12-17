using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public class CardDataTests
{
    public static TheoryData<string> NetworkTestCards =>
    [
        "4111111111111111",
        "4012888888881881",
        "5555555555554444",
        "2223003122003222",
        "378282246310005",
        "6011111111111117",
        "3530111333300000",
        "30569309025904",
        "6200000000000005",
    ];

    [Theory]
    [MemberData(nameof(NetworkTestCards))]
    public void Every_network_test_card_is_card_data_alone_or_inside_text(string card)
    {
        CardData.Contains(card).ShouldBeTrue();
        CardData.Contains($"Padaria {card} Central").ShouldBeTrue();
    }

    [Theory]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("5555-5555-5555-4444")]
    [InlineData("ref 1 4111111111111111")]
    [InlineData("index-1-4555637201984433171 paid with 4111111111111111")]
    [InlineData("reindex-1-4111111111111111")]
    [InlineData("%B4111111111111111^DOE/JOHN^2512101000000000000000000000000?")]
    [InlineData(";4111111111111111=25121010000000000000?")]
    public void Spaced_hyphenated_embedded_and_track_layouts_are_card_data(string text) =>
        CardData.Contains(text).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Padaria Central")]
    [InlineData("4111111111111112")]
    [InlineData("1234567812345670")]
    [InlineData("1765000000000")]
    [InlineData("638700000000000000")]
    [InlineData("411111111111")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("ref-2026-12-16-0001")]
    [InlineData("net-000001")]
    [InlineData("12345678-1234-1234-4111-111111111111")]
    [InlineData("4111111111111111abcdef0123456789")]
    [InlineData("traceparent: 00-0af7651916cd43dd8448eb211c80319c-4111111111111111-01")]
    [InlineData("{\"SpanId\":\"4111111111111111\",\"ParentId\":\"5555555555554444\"}")]
    [InlineData("span_id=4111111111111111")]
    [InlineData("\"ident\":\"index-1-4555637201984433171\",\"collectionIdent\":\"collection-0-4555637201984433171\"")]
    [InlineData("collection-0--6204129988301577262")]
    public void Text_without_a_card_number_is_not_card_data(string? text) =>
        CardData.Contains(text).ShouldBeFalse();

    [Fact]
    public void The_rejection_never_echoes_a_digit() =>
        CardData.Rejected.Message.Any(char.IsAsciiDigit).ShouldBeFalse();
}
