using Enterprise.SharedKernel;

namespace Enterprise.Billing.Tests;

public sealed class BillingUnitTests1
{
    public string ModuleTag => "Billing.Tests.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}