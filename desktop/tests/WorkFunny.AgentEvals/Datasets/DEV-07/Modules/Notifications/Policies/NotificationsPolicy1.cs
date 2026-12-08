using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Policies;

public sealed class NotificationsPolicy1
{
    public string ModuleTag => "Notifications.Policies.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}