using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Policies;

public sealed class NotificationsPolicy2
{
    public string ModuleTag => "Notifications.Policies.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}