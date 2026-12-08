using Enterprise.SharedKernel;

namespace Enterprise.Orders.Services;

public sealed class OrdersService2
{
    public string ModuleTag => "Orders.Services.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}