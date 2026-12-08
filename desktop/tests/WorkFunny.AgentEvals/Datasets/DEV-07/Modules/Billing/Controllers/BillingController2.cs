using Enterprise.SharedKernel;

namespace Enterprise.Billing.Controllers;

public sealed class BillingController2
{
    public string ModuleTag => "Billing.Controllers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}