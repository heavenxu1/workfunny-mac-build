using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Events;

public sealed class NotificationsEvent3
{
    public string ModuleTag => "Notifications.Events.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}