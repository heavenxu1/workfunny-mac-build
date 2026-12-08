using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Services;

public sealed class CatalogService3
{
    public string ModuleTag => "Catalog.Services.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}