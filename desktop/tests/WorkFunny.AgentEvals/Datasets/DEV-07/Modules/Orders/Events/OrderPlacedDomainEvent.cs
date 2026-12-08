using Enterprise.SharedKernel;

namespace Enterprise.Orders.Events;

public sealed record OrderPlacedDomainEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    string OrderId,
    string TenantId,
    decimal Amount) : IDomainEvent;