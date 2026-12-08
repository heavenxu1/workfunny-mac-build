using Enterprise.SharedKernel;

namespace Enterprise.Auth.Events;

public sealed class AuthEvent3
{
    public string ModuleTag => "Auth.Events.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}