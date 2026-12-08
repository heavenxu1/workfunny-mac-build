using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Tests;

public sealed class GatewayUnitTests2
{
    public string ModuleTag => "Gateway.Tests.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}