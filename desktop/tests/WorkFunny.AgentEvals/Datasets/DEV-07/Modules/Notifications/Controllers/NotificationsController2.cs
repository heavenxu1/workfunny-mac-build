using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Controllers;

public sealed class NotificationsController2
{
    public string ModuleTag => "Notifications.Controllers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}