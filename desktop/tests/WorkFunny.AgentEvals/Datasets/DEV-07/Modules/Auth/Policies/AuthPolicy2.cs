using Enterprise.SharedKernel;

namespace Enterprise.Auth.Policies;

public sealed class AuthPolicy2
{
    public string ModuleTag => "Auth.Policies.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}