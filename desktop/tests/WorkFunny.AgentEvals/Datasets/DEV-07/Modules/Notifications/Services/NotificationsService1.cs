using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Services;

public sealed class NotificationsService1
{
    public string ModuleTag => "Notifications.Services.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}