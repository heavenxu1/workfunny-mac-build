using Enterprise.SharedKernel;

namespace Enterprise.Orders.Models;

public sealed class OrdersDto2
{
    public string ModuleTag => "Orders.Models.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}