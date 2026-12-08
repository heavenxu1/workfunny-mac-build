using Enterprise.SharedKernel;

namespace Enterprise.Billing.Policies;

public sealed class BillingPolicy2
{
    public string ModuleTag => "Billing.Policies.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}