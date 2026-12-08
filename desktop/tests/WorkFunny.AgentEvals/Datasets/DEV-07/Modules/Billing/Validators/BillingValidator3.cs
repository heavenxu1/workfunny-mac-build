using Enterprise.SharedKernel;

namespace Enterprise.Billing.Validators;

public sealed class BillingValidator3
{
    public string ModuleTag => "Billing.Validators.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}