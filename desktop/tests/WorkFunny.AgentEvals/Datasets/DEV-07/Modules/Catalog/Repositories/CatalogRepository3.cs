using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Repositories;

public sealed class CatalogRepository3
{
    public string ModuleTag => "Catalog.Repositories.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}