using Enterprise.SharedKernel;

namespace Enterprise.Billing.Services;

public sealed class BillingService2
{
    public string ModuleTag => "Billing.Services.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}