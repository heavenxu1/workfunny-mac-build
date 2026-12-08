namespace OrderApi.Controllers;

public sealed record CreateOrderRequest(string CustomerId, string Sku, int Quantity, string? IdempotencyKey);
public sealed record UpdateOrderStatusRequest(string Status, string? Reason);
public sealed record OrderResponse(string OrderId, string CustomerId, string Status, decimal TotalAmount);

public sealed class UserOrderController
{
    // GET /api/v1/orders?page=1&pageSize=20 (Requires authenticated user; filters by current tenant)
    public (int StatusCode, IReadOnlyList<OrderResponse> Items) ListOrders(string? userId, int page = 1, int pageSize = 20)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (401, Array.Empty<OrderResponse>());
        if (page < 1 || pageSize is < 1 or > 100) return (400, Array.Empty<OrderResponse>());
        return (200, Array.Empty<OrderResponse>());
    }

    // GET /api/v1/orders/{orderId} (Returns 404 if missing, 403 if owned by another user)
    public (int StatusCode, OrderResponse? Order) GetOrder(string? userId, string orderId, string ownerId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (401, null);
        if (string.IsNullOrWhiteSpace(orderId)) return (400, null);
        if (!string.Equals(userId, ownerId, StringComparison.Ordinal)) return (403, null);
        return (200, new OrderResponse(orderId, ownerId, "Confirmed", 240.00m));
    }

    // POST /api/v1/orders (Validates Quantity > 0, enforces IdempotencyKey -> 409 on duplicate conflict)
    public (int StatusCode, string Message) CreateOrder(string? userId, CreateOrderRequest req, bool duplicateKey)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (401, "Unauthorized");
        if (req.Quantity <= 0 || string.IsNullOrWhiteSpace(req.Sku)) return (400, "Invalid quantity or SKU");
        if (duplicateKey) return (409, "Idempotency conflict");
        return (201, "Created");
    }

    // PATCH /api/v1/orders/{orderId}/status (Requires Admin role; only allows Paid/Shipped/Cancelled)
    public (int StatusCode, string Message) UpdateStatus(string? role, string orderId, UpdateOrderStatusRequest req)
    {
        if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase)) return (403, "Admin role required");
        if (req.Status is not ("Paid" or "Shipped" or "Cancelled")) return (400, "Unsupported status transition");
        return (200, "Updated");
    }

    // DELETE /api/v1/orders/{orderId} (Only Draft orders can be deleted; Confirmed -> 409)
    public (int StatusCode, string Message) CancelDraftOrder(string? userId, string currentStatus)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (401, "Unauthorized");
        if (!string.Equals(currentStatus, "Draft", StringComparison.OrdinalIgnoreCase)) return (409, "Only Draft orders may be deleted");
        return (204, "Deleted");
    }
}