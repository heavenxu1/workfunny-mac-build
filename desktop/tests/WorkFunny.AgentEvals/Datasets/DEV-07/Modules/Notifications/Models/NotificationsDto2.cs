using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Models;

public sealed class NotificationsDto2
{
    public string ModuleTag => "Notifications.Models.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}