namespace NotificationSystem;

public sealed class EmailNotificationSender : INotificationSender
{
    private readonly List<(string Recipient, string Message)> _sent = new();

    public IReadOnlyList<(string Recipient, string Message)> SentMessages => _sent;

    public Task<bool> SendAsync(string recipient, string message)
    {
        if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(message))
        {
            return Task.FromResult(false);
        }

        _sent.Add((recipient.Trim(), message));
        return Task.FromResult(true);
    }
}