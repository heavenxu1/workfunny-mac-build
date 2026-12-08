using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Models;

public sealed class NotificationsDto3
{
    public string ModuleTag => "Notifications.Models.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}