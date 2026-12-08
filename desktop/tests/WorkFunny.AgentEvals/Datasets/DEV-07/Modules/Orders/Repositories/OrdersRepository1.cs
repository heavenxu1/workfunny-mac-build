using Enterprise.SharedKernel;

namespace Enterprise.Orders.Repositories;

public sealed class OrdersRepository1
{
    public string ModuleTag => "Orders.Repositories.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}