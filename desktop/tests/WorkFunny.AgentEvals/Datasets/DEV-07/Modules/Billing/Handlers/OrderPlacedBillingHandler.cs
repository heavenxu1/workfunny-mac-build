using Enterprise.Orders.Events;

namespace Enterprise.Billing.Handlers;

public sealed class OrderPlacedBillingHandler
{
    public string SubscribedEvent => nameof(OrderPlacedDomainEvent);
    public bool ReserveQuota(OrderPlacedDomainEvent evt) => evt.Amount > 0m;
}