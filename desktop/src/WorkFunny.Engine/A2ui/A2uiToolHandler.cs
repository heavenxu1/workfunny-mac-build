using System.Text.Json;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.A2ui;

/// <summary>
/// Dedicated tool handler for <c>render_a2ui</c>.
/// Ensures A2UI surfaces can ONLY be emitted through this dedicated tool and
/// always carry forced <see cref="A2uiValidator.ForcedAiGeneratedBadge"/> metadata.
/// </summary>
public static class A2uiToolHandler
{
    public const string ToolName = A2uiValidator.DedicatedToolName;

    public static bool TryEmitFromTool(
        string callerToolName,
        JsonElement args,
        out A2uiValidationResult result,
        int maxJsonDepth = A2uiValidator.DefaultMaxJsonDepth)
    {
        if (!string.Equals(callerToolName, ToolName, StringComparison.Ordinal))
        {
            result = new A2uiValidationResult(
                IsValid: false,
                Surface: null,
                Errors: [$"Unauthorized A2UI emission attempt from tool '{callerToolName}'. Only '{ToolName}' may emit A2UI surfaces."],
                Warnings: []);
            return false;
        }

        var rawJson = args.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : args.GetRawText();

        result = A2uiValidator.ValidateJson(rawJson, overrideMode: null, maxJsonDepth: maxJsonDepth, emittedByTool: callerToolName);
        return result.IsValid;
    }

    public static string Execute(JsonElement args)
    {
        if (!TryEmitFromTool(ToolName, args, out var result) || result.Surface is null)
        {
            throw new ArgumentException($"render_a2ui validation failed: {string.Join("; ", result.Errors)}");
        }

        var response = new
        {
            ok = true,
            aiGeneratedBadge = result.Surface.AiGeneratedBadge,
            surface = result.Surface,
            warnings = result.Warnings
        };

        return JsonSerializer.Serialize(response, A2uiValidator.CreateJsonOptions());
    }
}
