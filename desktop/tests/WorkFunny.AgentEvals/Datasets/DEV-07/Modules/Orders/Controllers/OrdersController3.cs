using Enterprise.SharedKernel;

namespace Enterprise.Orders.Controllers;

public sealed class OrdersController3
{
    public string ModuleTag => "Orders.Controllers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}