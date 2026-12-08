namespace Enterprise.SharedKernel;
public interface IEventBus { Task PublishAsync<T>(T evt, CancellationToken ct = default) where T : IDomainEvent; }
