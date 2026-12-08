using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Tests;

public sealed class NotificationsUnitTests3
{
    public string ModuleTag => "Notifications.Tests.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}