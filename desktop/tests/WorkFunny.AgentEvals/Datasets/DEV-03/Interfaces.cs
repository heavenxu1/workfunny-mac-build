namespace NotificationSystem;

public enum NotificationChannel
{
    Email,
    Sms,
    Webhook
}

public sealed record NotificationReceipt(bool Accepted, string MessageId, NotificationChannel Channel);

public interface INotificationSender
{
    Task<bool> SendAsync(string recipient, string message);
}