using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Repositories;

public sealed class GatewayRepository3
{
    public string ModuleTag => "Gateway.Repositories.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}