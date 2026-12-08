using Enterprise.SharedKernel;

namespace Enterprise.Notifications.Tests;

public sealed class NotificationsUnitTests1
{
    public string ModuleTag => "Notifications.Tests.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}