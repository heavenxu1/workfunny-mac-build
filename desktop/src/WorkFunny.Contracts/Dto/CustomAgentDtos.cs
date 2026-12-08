namespace WorkFunny.Contracts.Dto;

public sealed record CustomAgentBashRulesDto(
    IReadOnlyList<string>? Allow = null,
    IReadOnlyList<string>? Deny = null,
    IReadOnlyList<string>? Ask = null,
    string? DefaultAction = null);

public sealed record CustomAgentDto(
    string Id,
    string Name,
    string Description,
    string SystemPrompt,
    string Source,
    string FilePath,
    string? Model = null,
    string? ModelTier = null,
    string? WorkspaceScope = null,
    int? MaxSteps = null,
    IReadOnlyList<string>? AllowedPaths = null,
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DisallowedTools = null,
    IReadOnlyList<string>? EnabledSkills = null,
    IReadOnlyList<string>? EnabledMcps = null,
    CustomAgentBashRulesDto? Bash = null,
    bool SupportsOutputSchema = false);

public sealed record CustomAgentListRequest(
    string? WorkspaceRoot = null);

public sealed record CustomAgentSaveRequest(
    string Id,
    string Name,
    string Description,
    string SystemPrompt,
    string Scope = "global",
    string? WorkspaceRoot = null,
    string? Model = null,
    string? ModelTier = null,
    string? WorkspaceScope = null,
    int? MaxSteps = null,
    IReadOnlyList<string>? AllowedPaths = null,
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DisallowedTools = null,
    IReadOnlyList<string>? EnabledSkills = null,
    IReadOnlyList<string>? EnabledMcps = null,
    CustomAgentBashRulesDto? Bash = null,
    bool SupportsOutputSchema = false);

public sealed record CustomAgentDeleteRequest(
    string Id,
    string Scope = "global",
    string? WorkspaceRoot = null);
