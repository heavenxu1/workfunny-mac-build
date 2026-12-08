using Enterprise.SharedKernel;

namespace Enterprise.Gateway.Validators;

public sealed class GatewayValidator2
{
    public string ModuleTag => "Gateway.Validators.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}