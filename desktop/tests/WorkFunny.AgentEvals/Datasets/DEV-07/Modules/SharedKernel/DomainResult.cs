namespace Enterprise.SharedKernel;
public sealed record DomainResult<T>(bool Success, T? Value, string? ErrorCode);
