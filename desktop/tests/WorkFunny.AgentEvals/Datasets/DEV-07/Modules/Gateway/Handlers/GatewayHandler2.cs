using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Handlers;

public sealed class GatewayHandler2
{
    public string ModuleTag => "Gateway.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}