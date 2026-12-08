using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Services;

public sealed class CatalogService1
{
    public string ModuleTag => "Catalog.Services.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}