using Lab.Checkout.Contracts;
using Lab.Orders;
using Lab.SharedKernel;

namespace Lab.Checkout.Tests;

public sealed class OrderEmailTests
{
    private static Result<Order> Place(string email) =>
        OrderRules.Place(Guid.NewGuid(), new PlaceOrderRequest(Guid.NewGuid(), email, [new OrderLine("sku", 1, 10m)]));

    [Theory]
    [InlineData("<img/src=x/onerror=alert(1)>@example.com")]
    [InlineData("\"ana\"@example.com")]
    [InlineData("ana silva@example.com")]
    [InlineData("not-an-email")]
    public void A_malicious_or_malformed_customer_email_is_refused(string email)
    {
        var placed = Place(email);

        placed.IsFailure.ShouldBeTrue();
        placed.Error.Code.ShouldBe("order.invalid_customer_email");
        placed.Error.Type.ShouldBe(ErrorType.Validation);
    }

    [Fact]
    public void A_valid_customer_email_is_stored_normalized()
    {
        var placed = Place("  Ana@Example.COM ");

        placed.IsSuccess.ShouldBeTrue();
        placed.Value.CustomerEmail.ShouldBe("ana@example.com");
    }
}
