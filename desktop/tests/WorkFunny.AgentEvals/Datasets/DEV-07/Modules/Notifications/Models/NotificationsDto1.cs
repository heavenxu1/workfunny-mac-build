using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Models;

public sealed class NotificationsDto1
{
    public string ModuleTag => "Notifications.Models.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}