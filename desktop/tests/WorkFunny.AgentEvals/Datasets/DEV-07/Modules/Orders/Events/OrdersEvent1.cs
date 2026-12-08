using Enterprise.SharedKernel;

namespace Enterprise.Orders.Events;

public sealed class OrdersEvent1
{
    public string ModuleTag => "Orders.Events.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}