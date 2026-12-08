namespace MiniOrder;

public sealed record OrderItem(string Sku, int Quantity, decimal UnitPrice);

public sealed record Coupon(string Code, decimal DiscountPercent);

public sealed record Order(string OrderId, IReadOnlyList<OrderItem> Items);

public sealed class OrderService
{
    public decimal CalculateTotal(Order order, Coupon? coupon)
    {
        ArgumentNullException.ThrowIfNull(order);

        decimal subtotal = 0m;
        foreach (var item in order.Items)
        {
            subtotal += item.Quantity * item.UnitPrice;
        }

        // Intentional null-reference defect: dereferences coupon without checking for null.
        decimal discountRate = coupon!.DiscountPercent / 100m;
        decimal total = subtotal * (1m - discountRate);
        return Math.Round(total, 2, MidpointRounding.AwayFromZero);
    }
}