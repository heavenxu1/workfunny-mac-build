using Enterprise.SharedKernel;

namespace Enterprise.Orders.Events;

public sealed class OrdersEvent3
{
    public string ModuleTag => "Orders.Events.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}