using Enterprise.SharedKernel;

namespace Enterprise.Billing.Events;

public sealed class BillingEvent3
{
    public string ModuleTag => "Billing.Events.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}