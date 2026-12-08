using Enterprise.SharedKernel;

namespace Enterprise.Orders.Tests;

public sealed class OrdersUnitTests1
{
    public string ModuleTag => "Orders.Tests.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}