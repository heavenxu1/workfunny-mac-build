using Enterprise.SharedKernel;

namespace Enterprise.Billing.Handlers;

public sealed class BillingHandler2
{
    public string ModuleTag => "Billing.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}