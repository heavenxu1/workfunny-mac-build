using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Models;

public sealed class CatalogDto3
{
    public string ModuleTag => "Catalog.Models.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}