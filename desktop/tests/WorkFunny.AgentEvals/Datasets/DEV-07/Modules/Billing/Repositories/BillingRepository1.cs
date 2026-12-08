using Enterprise.SharedKernel;

namespace Enterprise.Billing.Repositories;

public sealed class BillingRepository1
{
    public string ModuleTag => "Billing.Repositories.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}