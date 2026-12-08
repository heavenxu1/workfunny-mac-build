using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Repositories;

public sealed class NotificationsRepository2
{
    public string ModuleTag => "Notifications.Repositories.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}