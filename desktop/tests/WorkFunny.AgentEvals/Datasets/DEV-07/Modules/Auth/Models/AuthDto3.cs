using Enterprise.SharedKernel;

namespace Enterprise.Auth.Models;

public sealed class AuthDto3
{
    public string ModuleTag => "Auth.Models.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}