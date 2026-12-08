using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Repositories;

public sealed class GatewayRepository2
{
    public string ModuleTag => "Gateway.Repositories.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}