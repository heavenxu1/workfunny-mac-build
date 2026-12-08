using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Repositories;

public sealed class NotificationsRepository3
{
    public string ModuleTag => "Notifications.Repositories.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}