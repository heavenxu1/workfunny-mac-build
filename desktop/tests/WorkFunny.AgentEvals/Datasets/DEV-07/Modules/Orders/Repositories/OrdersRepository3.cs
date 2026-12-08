using Enterprise.SharedKernel;

namespace Enterprise.Orders.Repositories;

public sealed class OrdersRepository3
{
    public string ModuleTag => "Orders.Repositories.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}