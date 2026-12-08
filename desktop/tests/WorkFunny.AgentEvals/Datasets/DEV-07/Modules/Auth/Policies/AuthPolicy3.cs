using Enterprise.SharedKernel;

namespace Enterprise.Auth.Policies;

public sealed class AuthPolicy3
{
    public string ModuleTag => "Auth.Policies.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}