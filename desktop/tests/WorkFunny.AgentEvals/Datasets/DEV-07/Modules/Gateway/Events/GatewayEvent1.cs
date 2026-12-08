using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Events;

public sealed class GatewayEvent1
{
    public string ModuleTag => "Gateway.Events.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}