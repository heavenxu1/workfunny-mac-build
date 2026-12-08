using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Services;

public sealed class NotificationsService3
{
    public string ModuleTag => "Notifications.Services.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}