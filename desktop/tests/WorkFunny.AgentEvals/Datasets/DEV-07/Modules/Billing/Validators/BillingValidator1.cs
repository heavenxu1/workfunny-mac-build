using Enterprise.SharedKernel;

namespace Enterprise.Billing.Validators;

public sealed class BillingValidator1
{
    public string ModuleTag => "Billing.Validators.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}