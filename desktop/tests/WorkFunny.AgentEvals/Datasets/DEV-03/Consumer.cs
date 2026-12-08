namespace NotificationSystem;

public sealed class OrderNotificationCoordinator
{
    private readonly INotificationSender _sender;

    public OrderNotificationCoordinator(INotificationSender sender)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
    }

    public Task<bool> NotifyOrderConfirmedAsync(string customerEmail, string orderId)
    {
        return _sender.SendAsync(customerEmail, $"Order {orderId} confirmed.");
    }

    public Task<bool> NotifyOrderShippedAsync(string customerEmail, string orderId, string trackingNo)
    {
        return _sender.SendAsync(customerEmail, $"Order {orderId} shipped. Tracking: {trackingNo}");
    }
}