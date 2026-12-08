using Enterprise.SharedKernel;

namespace Enterprise.Auth.Handlers;

public sealed class AuthHandler2
{
    public string ModuleTag => "Auth.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}