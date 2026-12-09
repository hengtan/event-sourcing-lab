using Lab.Antifraud;
using Lab.Checkout.Contracts;
using Lab.Inventory;
using Lab.Orders;
using Lab.Payments;
using Lab.SharedKernel;

namespace Lab.Checkout.Tests;

public class CheckoutRulesTests
{
    private static PlaceOrderRequest Request(params OrderLine[] lines) => new(Guid.NewGuid(), "ana@example.com", lines);

    [Fact]
    public void An_order_total_is_the_sum_of_its_lines_and_starts_pending()
    {
        var order = OrderRules.Place(Guid.NewGuid(), Request(new OrderLine("a", 2, 10m), new OrderLine("b", 1, 5.5m)));

        order.IsSuccess.ShouldBeTrue();
        order.Value.Total.ShouldBe(25.5m);
        order.Value.Status.ShouldBe(OrderStatus.Pending);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_line_with_a_non_positive_quantity_is_rejected(int quantity)
    {
        var order = OrderRules.Place(Guid.NewGuid(), Request(new OrderLine("a", quantity, 10m)));

        order.IsFailure.ShouldBeTrue();
        order.Error.Type.ShouldBe(ErrorType.Validation);
    }

    [Fact]
    public void An_empty_order_is_rejected()
    {
        OrderRules.Place(Guid.NewGuid(), Request()).Error.Code.ShouldBe("order.empty");
    }

    [Fact]
    public void One_missing_unit_rejects_the_whole_order_so_nothing_is_half_reserved()
    {
        var available = new Dictionary<string, int> { ["a"] = 5, ["b"] = 0 };

        var shortage = StockPolicy.FindShortage(available, [new OrderLine("a", 2, 1m), new OrderLine("b", 1, 1m)]);

        shortage.ShouldBe(new StockPolicy.Shortage("b"));
    }

    [Fact]
    public void The_same_sku_on_two_lines_is_counted_together()
    {
        var available = new Dictionary<string, int> { ["a"] = 3 };

        StockPolicy.FindShortage(available, [new OrderLine("a", 2, 1m), new OrderLine("a", 2, 1m)]).ShouldNotBeNull();
        StockPolicy.FindShortage(available, [new OrderLine("a", 2, 1m), new OrderLine("a", 1, 1m)]).ShouldBeNull();
    }

    [Fact]
    public void An_unknown_sku_counts_as_out_of_stock()
    {
        StockPolicy.FindShortage(new Dictionary<string, int>(), [new OrderLine("ghost", 1, 1m)]).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(999.99, true)]
    [InlineData(1_000, true)]
    [InlineData(1_000.01, false)]
    public async Task The_gateway_approves_up_to_its_limit_and_declines_above_it(double amount, bool approved)
    {
        var result = await new LimitPaymentGateway(1_000m).ChargeAsync(Guid.NewGuid(), Guid.NewGuid(), (decimal)amount, default);

        result.Approved.ShouldBe(approved);
    }

    [Fact]
    public void Antifraud_flags_a_high_value_order_and_ignores_a_normal_one()
    {
        var normal = new OrderCreated(Guid.NewGuid(), Guid.NewGuid(), "a@b.c", [new OrderLine("a", 1, 100m)], 100m);
        var suspicious = normal with { Total = 6_000m };

        FraudRules.Evaluate(normal).ShouldBeNull();
        FraudRules.Evaluate(suspicious)!.Reason.ShouldBe("high_value");
    }

    [Fact]
    public void Antifraud_adds_up_signals_but_a_bulk_order_alone_is_not_enough()
    {
        var bulkOnly = new OrderCreated(Guid.NewGuid(), Guid.NewGuid(), "a@b.c", [new OrderLine("a", 10, 1m)], 10m);
        var both = bulkOnly with { Total = 6_000m };

        FraudRules.Evaluate(bulkOnly).ShouldBeNull();
        FraudRules.Evaluate(both)!.Score.ShouldBe(90);
    }
}
