using Enterprise.SharedKernel;

namespace Enterprise.Orders.Policies;

public sealed class OrdersPolicy2
{
    public string ModuleTag => "Orders.Policies.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}