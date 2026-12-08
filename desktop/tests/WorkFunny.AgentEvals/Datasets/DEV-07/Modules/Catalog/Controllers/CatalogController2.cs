using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Controllers;

public sealed class CatalogController2
{
    public string ModuleTag => "Catalog.Controllers.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}