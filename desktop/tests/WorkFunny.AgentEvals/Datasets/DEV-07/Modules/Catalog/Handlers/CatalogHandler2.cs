using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Handlers;

public sealed class CatalogHandler2
{
    public string ModuleTag => "Catalog.Handlers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}