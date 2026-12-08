using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Services;

public sealed class GatewayService3
{
    public string ModuleTag => "Gateway.Services.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}