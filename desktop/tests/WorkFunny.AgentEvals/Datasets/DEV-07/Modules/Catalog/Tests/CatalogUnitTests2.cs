using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Tests;

public sealed class CatalogUnitTests2
{
    public string ModuleTag => "Catalog.Tests.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}