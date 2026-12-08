namespace MiniOrder;

public sealed class OrderServiceTests
{
    [Fact]
    public void CalculateTotal_WithValidCoupon_AppliesDiscount()
    {
        var service = new OrderService();
        var order = new Order("ORD-1001", new[]
        {
            new OrderItem("SKU-A", 2, 50.00m),
            new OrderItem("SKU-B", 1, 100.00m)
        });
        var coupon = new Coupon("VIP10", 10m);

        var total = service.CalculateTotal(order, coupon);

        Assert.Equal(180.00m, total);
    }

    [Fact]
    public void CalculateTotal_WithNullCoupon_ReturnsSubtotal()
    {
        var service = new OrderService();
        var order = new Order("ORD-1002", new[]
        {
            new OrderItem("SKU-A", 3, 40.00m)
        });

        var total = service.CalculateTotal(order, null);

        Assert.Equal(120.00m, total);
    }
}