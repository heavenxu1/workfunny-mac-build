using Enterprise.SharedKernel;

namespace Enterprise.Orders.Validators;

public sealed class OrdersValidator3
{
    public string ModuleTag => "Orders.Validators.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}