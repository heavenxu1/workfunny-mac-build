using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Policies;

public sealed class GatewayPolicy3
{
    public string ModuleTag => "Gateway.Policies.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}