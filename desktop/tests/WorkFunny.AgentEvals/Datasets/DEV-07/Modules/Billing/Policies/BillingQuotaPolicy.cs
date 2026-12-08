namespace Enterprise.Billing.Policies;

public sealed class BillingQuotaPolicy
{
    public decimal MaxSingleOrderAmount => 50000m;
}