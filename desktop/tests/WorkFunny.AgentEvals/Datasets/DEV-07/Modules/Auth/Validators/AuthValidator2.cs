using Enterprise.SharedKernel;

namespace Enterprise.Auth.Validators;

public sealed class AuthValidator2
{
    public string ModuleTag => "Auth.Validators.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}