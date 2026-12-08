using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Tests;

public sealed class GatewayUnitTests3
{
    public string ModuleTag => "Gateway.Tests.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}