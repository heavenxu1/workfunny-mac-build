using Enterprise.SharedKernel;

namespace Enterprise.Billing.Handlers;

public sealed class BillingHandler3
{
    public string ModuleTag => "Billing.Handlers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}