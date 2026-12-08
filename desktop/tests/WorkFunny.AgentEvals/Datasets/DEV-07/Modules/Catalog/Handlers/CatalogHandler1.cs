using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Handlers;

public sealed class CatalogHandler1
{
    public string ModuleTag => "Catalog.Handlers.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}