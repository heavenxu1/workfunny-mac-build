using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Controllers;

public sealed class NotificationsController3
{
    public string ModuleTag => "Notifications.Controllers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}