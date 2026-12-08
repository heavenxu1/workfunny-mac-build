using Enterprise.SharedKernel;

namespace Enterprise.Orders.Policies;

public sealed class OrdersPolicy1
{
    public string ModuleTag => "Orders.Policies.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}