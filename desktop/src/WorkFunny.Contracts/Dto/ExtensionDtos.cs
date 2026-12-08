namespace WorkFunny.Contracts.Dto;

public sealed record McpServerConfigDto(
    string Name,
    string Transport,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    Dictionary<string, string>? Env = null,
    string? Url = null,
    Dictionary<string, string>? Headers = null,
    bool Enabled = true);

public sealed record McpSaveRequest(
    string Name,
    string Transport,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    Dictionary<string, string>? Env = null,
    string? Url = null,
    Dictionary<string, string>? Headers = null,
    bool Enabled = true);

public sealed record McpToggleRequest(
    string Name,
    bool Enabled);

public sealed record McpNameRequest(
    string Name);

public sealed record McpImportJsonRequest(
    string Json);

public sealed record McpTestResultDto(
    string Name,
    bool Ok,
    IReadOnlyList<string> Tools,
    string? Error = null);

public sealed record SkillSummaryDto(
    string Name,
    string Description,
    string FilePath,
    string Location = "user",
    bool DisableModelInvocation = false,
    string Context = "inline",
    string? Model = null,
    IReadOnlyList<string>? AllowedTools = null);

public sealed record SkillDetailDto(
    string Name,
    string Description,
    string Content,
    string FilePath,
    string Location = "user",
    bool DisableModelInvocation = false,
    string Context = "inline",
    string? Model = null,
    IReadOnlyList<string>? AllowedTools = null,
    string? HooksJson = null);

public sealed record SkillNameRequest(
    string Name);

public sealed record SkillSaveRequest(
    string Name,
    string Description,
    string Body);

public sealed record ExpertDto(
    string Id,
    string Name,
    string Description,
    string SystemPrompt,
    string? DefaultModel,
    IReadOnlyList<string> EnabledSkills,
    IReadOnlyList<string> EnabledMcps,
    string? KnowledgeScope,
    DateTimeOffset CreatedAt);

public sealed record ExpertSaveRequest(
    string? Id,
    string Name,
    string Description,
    string SystemPrompt,
    string? DefaultModel = null,
    IReadOnlyList<string>? EnabledSkills = null,
    IReadOnlyList<string>? EnabledMcps = null,
    string? KnowledgeScope = null);

public sealed record ExpertDeleteRequest(
    string Id);

public sealed record MarketplaceItemDto(
    string Id,
    string Kind,
    string Name,
    string Description,
    string Author,
    string Version,
    string PayloadJson,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<McpTemplateParamDto>? ConfigSchema = null,
    string? Category = null);

public sealed record MarketplaceInstallRequest(
    string Id);

public sealed record MarketplaceInstallResultDto(
    bool Installed,
    string Kind,
    string Name,
    string? Message = null);
