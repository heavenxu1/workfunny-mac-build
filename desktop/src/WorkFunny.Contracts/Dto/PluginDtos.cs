using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.Contracts.Dto;

public sealed record QuickCommandDto(
    string Id,
    string Category,
    string SubCategory,
    string Title,
    string Description,
    string Prompt,
    string SourcePluginId = "builtin",
    string? SlashCommand = null);

public sealed record CapabilityPackInfoDto(
    string Id,
    string Name,
    string Version,
    string Description,
    string Category,
    string Author,
    bool Installed,
    bool Enabled,
    bool IsBuiltIn,
    string? InstallDir,
    IReadOnlyList<string> Experts,
    IReadOnlyList<string> Skills,
    IReadOnlyList<string> Mcps,
    IReadOnlyList<string> QuickCommandIds,
    bool HasCommandHooks,
    bool HooksTrusted,
    string? TrustWarning = null);

public sealed record PluginManifestAuthorDto(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("url")] string? Url = null);

public sealed record PluginExpertSpec(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("systemPrompt")] string? SystemPrompt = null,
    [property: JsonPropertyName("defaultModel")] string? DefaultModel = null,
    [property: JsonPropertyName("enabledSkills")] IReadOnlyList<string>? EnabledSkills = null,
    [property: JsonPropertyName("enabledMcps")] IReadOnlyList<string>? EnabledMcps = null,
    [property: JsonPropertyName("knowledgeScope")] string? KnowledgeScope = null);

public sealed record PluginQuickCommandSpec(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("subCategory")] string? SubCategory = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("prompt")] string? Prompt = null,
    [property: JsonPropertyName("slashCommand")] string? SlashCommand = null);

/// <summary>
/// Unified manifest DTO supporting both workfunny-plugin.json and .claude-plugin/plugin.json formats.
/// Polymorphic fields (author, experts/agents, skills, mcps/mcpServers, hooks, quickCommands/commands)
/// are modeled as nullable <see cref="JsonElement"/> so callers can inspect either inline objects/arrays or relative file paths.
/// </summary>
public sealed record PluginManifest
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonPropertyName("keywords")]
    public IReadOnlyList<string>? Keywords { get; init; }

    [JsonPropertyName("author")]
    public JsonElement? Author { get; init; }

    [JsonPropertyName("experts")]
    public JsonElement? Experts { get; init; }

    [JsonPropertyName("agents")]
    public JsonElement? Agents { get; init; }

    [JsonPropertyName("skills")]
    public JsonElement? Skills { get; init; }

    [JsonPropertyName("mcps")]
    public JsonElement? Mcps { get; init; }

    [JsonPropertyName("mcpServers")]
    public JsonElement? McpServers { get; init; }

    [JsonPropertyName("hooks")]
    public JsonElement? Hooks { get; init; }

    [JsonPropertyName("quickCommands")]
    public JsonElement? QuickCommands { get; init; }

    [JsonPropertyName("commands")]
    public JsonElement? Commands { get; init; }
}

public sealed record PluginInstallRequest(
    string? SourceDir = null,
    string? BuiltInPackId = null);

public sealed record PluginToggleRequest(
    string Id,
    bool Enabled);

public sealed record PluginIdRequest(
    string Id);

public sealed record QuickCommandListRequest(
    string? Category = null,
    string? SubCategory = null,
    string? Query = null);

public sealed record PluginTrustHooksRequest(
    string Id,
    string? Sha256Hash = null);
