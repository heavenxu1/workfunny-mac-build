using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Validators;

public sealed class CatalogValidator3
{
    public string ModuleTag => "Catalog.Validators.3";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}