using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Models;

public sealed class GatewayDto2
{
    public string ModuleTag => "Gateway.Models.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}