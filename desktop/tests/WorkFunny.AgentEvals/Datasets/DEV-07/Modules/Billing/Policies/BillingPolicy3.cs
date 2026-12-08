using Enterprise.SharedKernel;

namespace Enterprise.Billing.Policies;

public sealed class BillingPolicy3
{
    public string ModuleTag => "Billing.Policies.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}