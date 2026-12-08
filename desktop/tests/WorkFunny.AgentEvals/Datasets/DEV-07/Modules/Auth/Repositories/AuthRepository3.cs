using Enterprise.SharedKernel;

namespace Enterprise.Auth.Repositories;

public sealed class AuthRepository3
{
    public string ModuleTag => "Auth.Repositories.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}