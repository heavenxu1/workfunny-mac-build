using Enterprise.SharedKernel;

namespace Enterprise.Auth.Services;

public sealed class AuthService1
{
    public string ModuleTag => "Auth.Services.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}