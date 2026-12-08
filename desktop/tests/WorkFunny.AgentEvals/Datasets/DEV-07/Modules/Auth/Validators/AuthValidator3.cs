using Enterprise.SharedKernel;

namespace Enterprise.Auth.Validators;

public sealed class AuthValidator3
{
    public string ModuleTag => "Auth.Validators.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}