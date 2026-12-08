using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Policies;

public sealed class GatewayPolicy2
{
    public string ModuleTag => "Gateway.Policies.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}