using Enterprise.SharedKernel;

namespace Enterprise.Orders.Services;

public sealed class OrdersService1
{
    public string ModuleTag => "Orders.Services.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}