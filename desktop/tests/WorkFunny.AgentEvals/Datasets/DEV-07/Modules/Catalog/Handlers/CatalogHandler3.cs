using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Handlers;

public sealed class CatalogHandler3
{
    public string ModuleTag => "Catalog.Handlers.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}