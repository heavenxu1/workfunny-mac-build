using Enterprise.SharedKernel;

namespace Enterprise.Auth.Controllers;

public sealed class AuthController2
{
    public string ModuleTag => "Auth.Controllers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}