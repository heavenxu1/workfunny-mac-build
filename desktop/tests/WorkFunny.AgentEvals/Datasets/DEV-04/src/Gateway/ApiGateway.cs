using Platform.Auth;
using Platform.Billing;

namespace Platform.Gateway;

public sealed class ApiGateway
{
    private readonly TokenValidator _validator = new();
    private readonly QuotaLedger _ledger = new();

    public string HandleRequest(AuthPrincipal principal, long estimatedCost)
    {
        if (!_validator.IsValid(principal, DateTimeOffset.UtcNow))
        {
            return "401 Unauthorized";
        }

        if (!_ledger.TryConsume(principal.TenantId, estimatedCost))
        {
            return "402 Payment Required";
        }

        return "200 OK";
    }
}