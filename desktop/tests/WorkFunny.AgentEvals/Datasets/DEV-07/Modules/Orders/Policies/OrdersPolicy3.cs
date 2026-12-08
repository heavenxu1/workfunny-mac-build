using Enterprise.SharedKernel;

namespace Enterprise.Orders.Policies;

public sealed class OrdersPolicy3
{
    public string ModuleTag => "Orders.Policies.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}