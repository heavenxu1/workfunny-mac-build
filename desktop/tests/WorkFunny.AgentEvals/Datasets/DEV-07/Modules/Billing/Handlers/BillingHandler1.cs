using Enterprise.SharedKernel;

namespace Enterprise.Billing.Handlers;

public sealed class BillingHandler1
{
    public string ModuleTag => "Billing.Handlers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}