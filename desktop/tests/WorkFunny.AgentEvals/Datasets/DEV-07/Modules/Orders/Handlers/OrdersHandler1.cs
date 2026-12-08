using Enterprise.SharedKernel;

namespace Enterprise.Orders.Handlers;

public sealed class OrdersHandler1
{
    public string ModuleTag => "Orders.Handlers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}