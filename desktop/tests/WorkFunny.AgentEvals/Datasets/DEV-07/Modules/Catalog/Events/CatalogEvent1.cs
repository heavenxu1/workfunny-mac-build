using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Events;

public sealed class CatalogEvent1
{
    public string ModuleTag => "Catalog.Events.1";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}