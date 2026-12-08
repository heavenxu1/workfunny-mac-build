using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Validators;

public sealed class GatewayValidator1
{
    public string ModuleTag => "Gateway.Validators.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}