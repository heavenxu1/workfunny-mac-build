using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Handlers;

public sealed class GatewayHandler1
{
    public string ModuleTag => "Gateway.Handlers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}