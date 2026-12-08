using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Repositories;

public sealed class NotificationsRepository1
{
    public string ModuleTag => "Notifications.Repositories.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}