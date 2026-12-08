using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Controllers;

public sealed class GatewayController1
{
    public string ModuleTag => "Gateway.Controllers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}