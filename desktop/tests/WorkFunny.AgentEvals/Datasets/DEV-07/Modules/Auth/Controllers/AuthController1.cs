using Enterprise.SharedKernel;

namespace Enterprise.Auth.Controllers;

public sealed class AuthController1
{
    public string ModuleTag => "Auth.Controllers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}