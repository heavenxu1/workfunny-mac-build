using Enterprise.SharedKernel;

namespace Enterprise.Billing.Controllers;

public sealed class BillingController3
{
    public string ModuleTag => "Billing.Controllers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}