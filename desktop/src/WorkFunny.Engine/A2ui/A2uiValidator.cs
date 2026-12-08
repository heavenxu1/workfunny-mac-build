using System.Text.Json;
using System.Text.Json.Serialization;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.A2ui;

/// <summary>
/// Validates A2UI 1.0 surface payloads in <see cref="A2uiValidationMode.Strict"/> or
/// <see cref="A2uiValidationMode.Lenient"/> mode using iterative <see cref="Stack{T}"/> graph traversal.
/// </summary>
public static class A2uiValidator
{
    public const int DefaultMaxJsonDepth = 32;
    public const int MaxComponentGraphDepth = 12;
    public const string ForcedAiGeneratedBadge = "AI 生成";
    public const string DedicatedToolName = "render_a2ui";

    private static readonly HashSet<string> KnownComponentTypes = new(StringComparer.Ordinal)
    {
        "Column", "Row", "Card", "Text", "Heading", "Button", "Badge", "Image",
        "Divider", "List", "ListItem", "TextField", "CheckBox", "Select",
        "Tabs", "TabItem", "Progress", "Code", "Markdown", "Chart", "Table",
        "KeyValue", "Modal"
    };

    private static readonly HashSet<string> MediaPropNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "src", "url", "image", "imageUrl", "icon", "avatar", "poster", "backgroundImage", "href"
    };

    private static readonly HashSet<string> AllowedRasterDataPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "data:image/png", "data:image/jpeg", "data:image/jpg", "data:image/webp", "data:image/gif"
    };

    public static JsonSerializerOptions CreateJsonOptions(int maxDepth = DefaultMaxJsonDepth)
    {
        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            MaxDepth = maxDepth,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }

    /// <summary>
    /// Parses and validates a raw A2UI 1.0 JSON string using <see cref="JsonSerializerOptions.MaxDepth"/>.
    /// </summary>
    public static A2uiValidationResult ValidateJson(
        string rawJson,
        A2uiValidationMode? overrideMode = null,
        int maxJsonDepth = DefaultMaxJsonDepth,
        string emittedByTool = DedicatedToolName)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Fail("A2UI payload JSON cannot be empty.");
        }

        A2uiSurfacePayloadDto? payload;
        try
        {
            var options = CreateJsonOptions(maxJsonDepth);
            payload = JsonSerializer.Deserialize<A2uiSurfacePayloadDto>(rawJson, options);
        }
        catch (JsonException ex)
        {
            return Fail($"Invalid A2UI JSON (or MaxDepth {maxJsonDepth} exceeded): {ex.Message}");
        }

        if (payload is null)
        {
            return Fail("A2UI payload deserialized to null.");
        }

        if (overrideMode.HasValue)
        {
            payload = payload with { Mode = overrideMode.Value };
        }

        return Validate(payload, emittedByTool);
    }

    /// <summary>
    /// Validates a deserialized <see cref="A2uiSurfacePayloadDto"/>.
    /// </summary>
    public static A2uiValidationResult Validate(
        A2uiSurfacePayloadDto payload,
        string emittedByTool = DedicatedToolName)
    {
        if (!string.Equals(emittedByTool, DedicatedToolName, StringComparison.Ordinal))
        {
            return Fail($"A2UI surfaces may only be emitted by dedicated tool '{DedicatedToolName}', not '{emittedByTool}'.");
        }

        var errors = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(payload.SurfaceId))
        {
            errors.Add("A2UI surfaceId is required.");
        }

        if (string.IsNullOrWhiteSpace(payload.Root))
        {
            errors.Add("A2UI root component id is required.");
        }

        if (payload.Components is null || payload.Components.Count == 0)
        {
            errors.Add("A2UI components list cannot be empty.");
            return new A2uiValidationResult(false, null, errors, warnings);
        }

        // Index components and detect duplicate IDs
        var componentMap = new Dictionary<string, A2uiComponentDto>(StringComparer.Ordinal);
        foreach (var comp in payload.Components)
        {
            if (string.IsNullOrWhiteSpace(comp.Id))
            {
                errors.Add("Component id cannot be empty.");
                continue;
            }

            if (!componentMap.TryAdd(comp.Id, comp))
            {
                errors.Add($"Duplicate component id '{comp.Id}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.Root) && !componentMap.ContainsKey(payload.Root))
        {
            errors.Add($"Root component '{payload.Root}' was not found in components.");
        }

        if (errors.Count > 0)
        {
            return new A2uiValidationResult(false, null, errors, warnings);
        }

        // Iterative Stack<T> traversal for cycle detection & depth cap (no recursion)
        ValidateGraphIterative(payload.Root, componentMap, errors);
        if (errors.Count > 0)
        {
            return new A2uiValidationResult(false, null, errors, warnings);
        }

        var dataContext = payload.Data ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var evaluatedProps = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
        var normalizedComponents = new List<A2uiComponentDto>(payload.Components.Count);

        foreach (var comp in payload.Components)
        {
            var compType = comp.Type?.Trim() ?? string.Empty;
            if (!KnownComponentTypes.Contains(compType))
            {
                if (payload.Mode == A2uiValidationMode.Strict)
                {
                    errors.Add($"Unknown A2UI component type '{comp.Type}' on component '{comp.Id}' in Strict mode.");
                    continue;
                }

                warnings.Add($"Unknown A2UI component type '{comp.Type}' on component '{comp.Id}' downgraded in Lenient mode.");
            }

            var evalMap = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (comp.Props is not null)
            {
                foreach (var (propName, propValue) in comp.Props)
                {
                    if (!A2uiFunctionEvaluator.TryEvaluate(propValue, dataContext, out var evaluated, out var evalError))
                    {
                        errors.Add($"Component '{comp.Id}' prop '{propName}' expression error: {evalError}");
                        continue;
                    }

                    if (!ValidateMediaPropsRecursiveIterative(comp.Id, compType, propName, evaluated, out var mediaError))
                    {
                        errors.Add(mediaError!);
                        continue;
                    }

                    evalMap[propName] = evaluated;
                }
            }

            evaluatedProps[comp.Id] = evalMap;
            normalizedComponents.Add(comp with { Type = compType });
        }

        if (errors.Count > 0)
        {
            return new A2uiValidationResult(false, null, errors, warnings);
        }

        var surface = new A2uiValidatedSurfaceDto(
            SurfaceId: payload.SurfaceId,
            Root: payload.Root,
            Components: normalizedComponents,
            Data: dataContext,
            EvaluatedProps: evaluatedProps,
            AiGeneratedBadge: ForcedAiGeneratedBadge,
            EmittedByTool: DedicatedToolName,
            Mode: payload.Mode,
            Warnings: warnings);

        return new A2uiValidationResult(true, surface, errors, warnings);
    }

    private static void ValidateGraphIterative(
        string rootId,
        IReadOnlyDictionary<string, A2uiComponentDto> componentMap,
        List<string> errors)
    {
        var activePath = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(string Id, int Depth, bool Exiting)>();

        stack.Push((rootId, 1, false));

        while (stack.Count > 0)
        {
            var (id, depth, exiting) = stack.Pop();

            if (exiting)
            {
                activePath.Remove(id);
                visited.Add(id);
                continue;
            }

            if (depth > MaxComponentGraphDepth)
            {
                errors.Add($"Component graph depth {depth} at '{id}' exceeds maximum allowed depth of {MaxComponentGraphDepth}.");
                return;
            }

            if (activePath.Contains(id))
            {
                errors.Add($"Cycle detected in A2UI component graph at component '{id}'.");
                return;
            }

            if (!componentMap.TryGetValue(id, out var comp))
            {
                errors.Add($"Referenced child component '{id}' does not exist.");
                return;
            }

            activePath.Add(id);
            stack.Push((id, depth, true));

            if (!string.IsNullOrWhiteSpace(comp.Child))
            {
                stack.Push((comp.Child!, depth + 1, false));
            }

            if (comp.Children is not null)
            {
                for (var i = comp.Children.Count - 1; i >= 0; i--)
                {
                    var childId = comp.Children[i];
                    if (string.IsNullOrWhiteSpace(childId))
                    {
                        errors.Add($"Component '{id}' contains an empty child reference.");
                        return;
                    }
                    stack.Push((childId, depth + 1, false));
                }
            }
        }

        // Also check any disconnected components for cycles using iterative Stack<T>
        foreach (var startId in componentMap.Keys)
        {
            if (visited.Contains(startId))
            {
                continue;
            }

            stack.Push((startId, 1, false));
            while (stack.Count > 0)
            {
                var (id, depth, exiting) = stack.Pop();
                if (exiting)
                {
                    activePath.Remove(id);
                    visited.Add(id);
                    continue;
                }

                if (depth > MaxComponentGraphDepth)
                {
                    errors.Add($"Component graph depth {depth} at '{id}' exceeds maximum allowed depth of {MaxComponentGraphDepth}.");
                    return;
                }

                if (activePath.Contains(id))
                {
                    errors.Add($"Cycle detected in A2UI component graph at component '{id}'.");
                    return;
                }

                if (visited.Contains(id))
                {
                    continue;
                }

                if (!componentMap.TryGetValue(id, out var comp))
                {
                    errors.Add($"Referenced child component '{id}' does not exist.");
                    return;
                }

                activePath.Add(id);
                stack.Push((id, depth, true));

                if (!string.IsNullOrWhiteSpace(comp.Child))
                {
                    stack.Push((comp.Child!, depth + 1, false));
                }

                if (comp.Children is not null)
                {
                    for (var i = comp.Children.Count - 1; i >= 0; i--)
                    {
                        stack.Push((comp.Children[i], depth + 1, false));
                    }
                }
            }
        }
    }

    private static bool ValidateMediaPropsRecursiveIterative(
        string componentId,
        string componentType,
        string propName,
        JsonElement value,
        out string? error)
    {
        var stack = new Stack<(string Key, JsonElement Element)>();
        stack.Push((propName, value));

        while (stack.Count > 0)
        {
            var (key, el) = stack.Pop();
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                {
                    var text = el.GetString() ?? string.Empty;
                    var isMediaContext = MediaPropNames.Contains(key) ||
                                         string.Equals(componentType, "Image", StringComparison.Ordinal);

                    if (!ValidateMediaString(text, isMediaContext, out var reason))
                    {
                        error = $"Component '{componentId}' prop '{key}' rejected: {reason}";
                        return false;
                    }
                    break;
                }
                case JsonValueKind.Object:
                    foreach (var p in el.EnumerateObject())
                    {
                        stack.Push((p.Name, p.Value));
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray())
                    {
                        stack.Push((key, item));
                    }
                    break;
            }
        }

        error = null;
        return true;
    }

    public static bool ValidateMediaString(string rawValue, bool isMediaContext, out string? reason)
    {
        var trimmed = rawValue.Trim();
        var lower = trimmed.ToLowerInvariant();
        var compact = lower.Replace(" ", string.Empty, StringComparison.Ordinal);

        // Always reject SVG data URIs anywhere (even outside explicit media props)
        if (compact.StartsWith("data:image/svg+xml", StringComparison.Ordinal) ||
            compact.StartsWith("data:image/svg%2bxml", StringComparison.Ordinal))
        {
            reason = "data:image/svg+xml is forbidden for security.";
            return false;
        }

        if (!isMediaContext)
        {
            reason = null;
            return true;
        }

        if (string.IsNullOrEmpty(trimmed))
        {
            reason = null;
            return true;
        }

        if (lower.StartsWith("http://", StringComparison.Ordinal) ||
            lower.StartsWith("https://", StringComparison.Ordinal) ||
            lower.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "Remote http:// or https:// media URLs are forbidden in A2UI.";
            return false;
        }

        if (lower.StartsWith("javascript:", StringComparison.Ordinal) ||
            lower.StartsWith("vbscript:", StringComparison.Ordinal) ||
            lower.StartsWith("file:", StringComparison.Ordinal))
        {
            reason = "Executable or local file URI schemes are forbidden in A2UI media.";
            return false;
        }

        if (lower.StartsWith("data:", StringComparison.Ordinal))
        {
            var allowed = AllowedRasterDataPrefixes.Any(prefix =>
                compact.StartsWith(prefix + ";", StringComparison.Ordinal) ||
                compact.StartsWith(prefix + ",", StringComparison.Ordinal));
            if (!allowed)
            {
                reason = "Only raster data:image/{png,jpeg,jpg,webp,gif} URIs are permitted.";
                return false;
            }
            reason = null;
            return true;
        }

        if (lower.StartsWith("app://workfunny.local/", StringComparison.Ordinal))
        {
            if (trimmed.Contains("..", StringComparison.Ordinal))
            {
                reason = "Path traversal is forbidden in app:// media URLs.";
                return false;
            }
            reason = null;
            return true;
        }

        // Relative local asset path (no scheme, no traversal)
        if (!trimmed.Contains("://", StringComparison.Ordinal) && !trimmed.Contains("..", StringComparison.Ordinal))
        {
            reason = null;
            return true;
        }

        reason = "Unsupported media URL scheme.";
        return false;
    }

    private static A2uiValidationResult Fail(string error)
        => new(false, null, [error], []);
}
