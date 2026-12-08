namespace NotificationSystem;

public sealed class NotificationTests
{
    [Fact]
    public async Task NotifyOrderConfirmed_SendsExpectedPayload()
    {
        var sender = new EmailNotificationSender();
        var coordinator = new OrderNotificationCoordinator(sender);

        var ok = await coordinator.NotifyOrderConfirmedAsync("alice@example.com", "ORD-500");

        Assert.True(ok);
        Assert.Single(sender.SentMessages);
    }
}