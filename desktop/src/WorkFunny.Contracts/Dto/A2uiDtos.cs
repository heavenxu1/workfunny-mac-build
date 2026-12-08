using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.Contracts.Dto;

/// <summary>
/// Validation strictness mode for A2UI 1.0 payloads.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum A2uiValidationMode
{
    Lenient,
    Strict
}

/// <summary>
/// A single UI component node in an A2UI 1.0 surface graph.
/// </summary>
public sealed record A2uiComponentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("props")] IReadOnlyDictionary<string, JsonElement>? Props = null,
    [property: JsonPropertyName("children")] IReadOnlyList<string>? Children = null,
    [property: JsonPropertyName("child")] string? Child = null);

/// <summary>
/// Raw A2UI 1.0 surface payload submitted by the dedicated render_a2ui tool.
/// </summary>
public sealed record A2uiSurfacePayloadDto(
    [property: JsonPropertyName("surfaceId")] string SurfaceId,
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("components")] IReadOnlyList<A2uiComponentDto> Components,
    [property: JsonPropertyName("data")] IReadOnlyDictionary<string, JsonElement>? Data = null,
    [property: JsonPropertyName("mode")] A2uiValidationMode Mode = A2uiValidationMode.Strict);

/// <summary>
/// Validated A2UI 1.0 surface emitted to the frontend.
/// Always carries forced <see cref="AiGeneratedBadge"/> metadata to prevent approval spoofing.
/// </summary>
public sealed record A2uiValidatedSurfaceDto(
    [property: JsonPropertyName("surfaceId")] string SurfaceId,
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("components")] IReadOnlyList<A2uiComponentDto> Components,
    [property: JsonPropertyName("data")] IReadOnlyDictionary<string, JsonElement> Data,
    [property: JsonPropertyName("evaluatedProps")] IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> EvaluatedProps,
    [property: JsonPropertyName("aiGeneratedBadge")] string AiGeneratedBadge,
    [property: JsonPropertyName("emittedByTool")] string EmittedByTool,
    [property: JsonPropertyName("mode")] A2uiValidationMode Mode,
    [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings);

/// <summary>
/// Result of validating an A2UI 1.0 payload.
/// </summary>
public sealed record A2uiValidationResult(
    bool IsValid,
    A2uiValidatedSurfaceDto? Surface,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);
