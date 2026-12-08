using Enterprise.SharedKernel;

namespace Enterprise.Auth.Events;

public sealed class AuthEvent2
{
    public string ModuleTag => "Auth.Events.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}