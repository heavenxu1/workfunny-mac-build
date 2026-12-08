using Enterprise.SharedKernel;

namespace Enterprise.Billing.Models;

public sealed class BillingDto3
{
    public string ModuleTag => "Billing.Models.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}