using Enterprise.SharedKernel;

namespace Enterprise.Auth.Policies;

public sealed class AuthPolicy1
{
    public string ModuleTag => "Auth.Policies.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}