using Enterprise.SharedKernel;

namespace Enterprise.Orders.Controllers;

public sealed class OrdersController1
{
    public string ModuleTag => "Orders.Controllers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}