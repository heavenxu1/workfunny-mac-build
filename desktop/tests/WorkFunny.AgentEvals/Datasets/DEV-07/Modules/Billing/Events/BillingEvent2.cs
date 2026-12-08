using Enterprise.SharedKernel;

namespace Enterprise.Billing.Events;

public sealed class BillingEvent2
{
    public string ModuleTag => "Billing.Events.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}