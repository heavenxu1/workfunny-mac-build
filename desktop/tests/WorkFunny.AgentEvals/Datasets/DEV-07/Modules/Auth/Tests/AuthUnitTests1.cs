using Enterprise.SharedKernel;

namespace Enterprise.Auth.Tests;

public sealed class AuthUnitTests1
{
    public string ModuleTag => "Auth.Tests.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}