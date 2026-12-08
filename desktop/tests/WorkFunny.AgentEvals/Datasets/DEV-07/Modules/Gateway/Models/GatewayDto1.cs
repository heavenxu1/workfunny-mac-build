using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Models;

public sealed class GatewayDto1
{
    public string ModuleTag => "Gateway.Models.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}