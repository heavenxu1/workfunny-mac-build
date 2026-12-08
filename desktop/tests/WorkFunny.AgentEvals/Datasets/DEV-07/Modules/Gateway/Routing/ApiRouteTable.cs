namespace Enterprise.Gateway.Routing;

public sealed class ApiRouteTable
{
    public IReadOnlyDictionary<string, string> Routes { get; } = new Dictionary<string, string>
    {
        ["/api/v1/orders"] = "Enterprise.Orders.Controllers.OrderEntryController",
        ["/api/v1/auth"] = "Enterprise.Auth.Controllers.AuthController1",
        ["/api/v1/catalog"] = "Enterprise.Catalog.Controllers.CatalogController1"
    };
}