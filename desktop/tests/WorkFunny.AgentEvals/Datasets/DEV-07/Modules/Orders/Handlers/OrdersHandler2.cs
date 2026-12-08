using Enterprise.SharedKernel;

namespace Enterprise.Orders.Handlers;

public sealed class OrdersHandler2
{
    public string ModuleTag => "Orders.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}