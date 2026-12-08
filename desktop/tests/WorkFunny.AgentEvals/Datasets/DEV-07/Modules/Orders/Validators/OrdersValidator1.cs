using Enterprise.SharedKernel;

namespace Enterprise.Orders.Validators;

public sealed class OrdersValidator1
{
    public string ModuleTag => "Orders.Validators.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}