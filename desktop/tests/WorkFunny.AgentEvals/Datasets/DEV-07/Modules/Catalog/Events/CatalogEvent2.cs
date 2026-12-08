using Enterprise.SharedKernel;

namespace Enterprise.Catalog.Events;

public sealed class CatalogEvent2
{
    public string ModuleTag => "Catalog.Events.2";

    public DomainResult<string> Describe(CorrelationContext ctx)
    {
        return new DomainResult<string>(true, $"{ModuleTag}:{ctx.TraceId}", null);
    }
}