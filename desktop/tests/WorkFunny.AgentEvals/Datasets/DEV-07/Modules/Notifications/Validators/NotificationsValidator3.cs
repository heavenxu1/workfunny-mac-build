using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Validators;

public sealed class NotificationsValidator3
{
    public string ModuleTag => "Notifications.Validators.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}