using System.Text.Json;
using Lab.Checkout.Contracts;

namespace Lab.Checkout.Tests;

public sealed class SetStockRequestTests
{
    [Fact]
    public void A_body_without_available_is_refused_instead_of_setting_the_stock_to_zero()
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<SetStockRequest>("{}", JsonSerializerOptions.Web));
    }

    [Fact]
    public void A_body_with_available_reads_the_value_sent()
    {
        JsonSerializer.Deserialize<SetStockRequest>("""{"available":7}""", JsonSerializerOptions.Web)!.Available.ShouldBe(7);
    }
}
