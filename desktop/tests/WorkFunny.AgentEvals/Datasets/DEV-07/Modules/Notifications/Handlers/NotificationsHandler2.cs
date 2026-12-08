using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Handlers;

public sealed class NotificationsHandler2
{
    public string ModuleTag => "Notifications.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}