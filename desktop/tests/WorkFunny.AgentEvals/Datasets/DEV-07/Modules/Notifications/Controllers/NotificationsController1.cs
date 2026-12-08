using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Controllers;

public sealed class NotificationsController1
{
    public string ModuleTag => "Notifications.Controllers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}