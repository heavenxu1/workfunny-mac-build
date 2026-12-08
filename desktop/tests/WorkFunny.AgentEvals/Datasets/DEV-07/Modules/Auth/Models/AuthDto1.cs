using Enterprise.SharedKernel;

namespace Enterprise.Auth.Models;

public sealed class AuthDto1
{
    public string ModuleTag => "Auth.Models.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}