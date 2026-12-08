using Enterprise.SharedKernel;

namespace Enterprise.Billing.Models;

public sealed class BillingDto1
{
    public string ModuleTag => "Billing.Models.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}