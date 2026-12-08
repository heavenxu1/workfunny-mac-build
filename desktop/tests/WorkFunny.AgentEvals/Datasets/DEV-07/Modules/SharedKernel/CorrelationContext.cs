namespace Enterprise.SharedKernel;
public sealed record CorrelationContext(string TraceId, string TenantId, string ActorId);
