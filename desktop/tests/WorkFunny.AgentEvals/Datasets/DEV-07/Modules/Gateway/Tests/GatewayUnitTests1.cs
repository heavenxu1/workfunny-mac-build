using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Tests;

public sealed class GatewayUnitTests1
{
    public string ModuleTag => "Gateway.Tests.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}