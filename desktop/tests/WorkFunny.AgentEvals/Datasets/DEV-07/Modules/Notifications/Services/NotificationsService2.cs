using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Services;

public sealed class NotificationsService2
{
    public string ModuleTag => "Notifications.Services.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}