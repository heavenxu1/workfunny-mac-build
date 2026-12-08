namespace WorkFunny.Contracts.Dto;

public sealed record SandboxExecutionOptions(
    bool EnableRestrictedToken = true,
    bool EnableLowIntegrity = false,
    bool EnableEgressProxy = false,
    string? ProxyUrl = null,
    string? SessionId = null,
    long JobMemoryLimitBytes = 2L * 1024 * 1024 * 1024,
    int ActiveProcessLimit = 64,
    IReadOnlyCollection<string>? EnvAllowlist = null);

public sealed record SandboxExecutionDiagnostic(
    bool SandboxRequested,
    bool TokenRestricted,
    bool LowIntegrityApplied,
    bool JobObjectAttached,
    bool EgressProxyInjected,
    string? TempDirectory = null,
    string? FallbackReason = null,
    int? NativeErrorCode = null);

public sealed record SandboxEgressBlockedEvent(
    string SessionId,
    string Host,
    int Port,
    string Method,
    string Reason,
    DateTimeOffset Timestamp);

public sealed record SandboxApproveEgressDomainRequest(
    string Host,
    string? SessionId = null);

public sealed record SandboxStatusDto(
    bool IsWindows,
    bool SandboxSupported,
    bool ProxyRunning,
    string? ProxyListenEndpoint,
    IReadOnlyList<string> DefaultAllowedDomains,
    IReadOnlyList<string> SessionAllowedDomains);
