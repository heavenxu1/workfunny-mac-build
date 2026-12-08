using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Tests;

public sealed class NotificationsUnitTests2
{
    public string ModuleTag => "Notifications.Tests.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}