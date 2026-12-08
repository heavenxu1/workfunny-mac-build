using Enterprise.SharedKernel;
using Enterprise.Orders.Events;

namespace Enterprise.Orders.Services;

public sealed class OrderSubmissionService
{
    private readonly IEventBus _eventBus;

    public OrderSubmissionService(IEventBus eventBus) => _eventBus = eventBus;

    public Task SubmitAsync(string orderId, string tenantId, decimal amount, CancellationToken ct)
    {
        return _eventBus.PublishAsync(new OrderPlacedDomainEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, orderId, tenantId, amount), ct);
    }
}