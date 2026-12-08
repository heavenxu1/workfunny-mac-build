namespace Platform.Billing;

public sealed class QuotaLedger
{
    private readonly Dictionary<string, long> _creditsByTenant = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tenant-alpha"] = 5000,
        ["tenant-beta"] = 120
    };

    public bool TryConsume(string tenantId, long amount)
    {
        if (!_creditsByTenant.TryGetValue(tenantId, out var remaining) || remaining < amount)
        {
            return false;
        }

        _creditsByTenant[tenantId] = remaining - amount;
        return true;
    }
}