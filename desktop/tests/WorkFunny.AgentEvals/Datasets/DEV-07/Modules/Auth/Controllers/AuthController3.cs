using Enterprise.SharedKernel;

namespace Enterprise.Auth.Controllers;

public sealed class AuthController3
{
    public string ModuleTag => "Auth.Controllers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}