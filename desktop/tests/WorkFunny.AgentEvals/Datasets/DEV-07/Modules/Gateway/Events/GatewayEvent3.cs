using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Events;

public sealed class GatewayEvent3
{
    public string ModuleTag => "Gateway.Events.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}