using Enterprise.SharedKernel;

namespace Enterprise.Auth.Handlers;

public sealed class AuthHandler3
{
    public string ModuleTag => "Auth.Handlers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}