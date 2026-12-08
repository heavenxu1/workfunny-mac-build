using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Handlers;

public sealed class NotificationsHandler3
{
    public string ModuleTag => "Notifications.Handlers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}