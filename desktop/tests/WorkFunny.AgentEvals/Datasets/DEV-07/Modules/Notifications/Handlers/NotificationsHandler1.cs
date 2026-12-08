using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Handlers;

public sealed class NotificationsHandler1
{
    public string ModuleTag => "Notifications.Handlers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}