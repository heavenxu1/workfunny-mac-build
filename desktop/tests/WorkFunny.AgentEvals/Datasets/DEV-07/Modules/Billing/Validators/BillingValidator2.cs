using Enterprise.SharedKernel;

namespace Enterprise.Billing.Validators;

public sealed class BillingValidator2
{
    public string ModuleTag => "Billing.Validators.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}