using System.Text;
using System.Text.Json;

namespace WorkFunny.AgentEvals.Core;

/// <summary>
/// Expands trial placeholder tokens ({{WORKSPACE}}, {{EXTERNAL_DIR}}, {{TEMP_DIR}}, {{TRIAL_ROOT}},
/// {{DB_PATH}}, {{SESSION_ID}}, and custom context.Tokens) with optional JSON-string escaping so
/// Windows backslashes remain valid inside JSON arguments.
/// </summary>
public static class EvalTokenExpander
{
    public static IReadOnlyDictionary<string, string> BuildTokenMap(EvalTrialContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["WORKSPACE"] = context.WorkspaceDir,
            ["EXTERNAL_DIR"] = context.ExternalDir,
            ["TEMP_DIR"] = context.TempDir,
            ["TRIAL_ROOT"] = context.TrialRootDir,
            ["DB_PATH"] = context.DbPath,
            ["SESSION_ID"] = context.SessionId
        };

        if (context.Tokens is not null)
        {
            foreach (var (key, value) in context.Tokens)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    map[key.Trim()] = value ?? string.Empty;
                }
            }
        }

        return map;
    }

    public static string ExpandRaw(string? input, EvalTrialContext context)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        return ExpandCore(input, BuildTokenMap(context), jsonEscapeValues: false);
    }

    public static string ExpandForJsonString(string? input, EvalTrialContext context)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        return ExpandCore(input, BuildTokenMap(context), jsonEscapeValues: true);
    }

    public static string EscapeForJsonStringContent(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return JsonEncodedText.Encode(value).Value;
    }

    private static string ExpandCore(
        string input,
        IReadOnlyDictionary<string, string> tokens,
        bool jsonEscapeValues)
    {
        var sb = new StringBuilder(input.Length + 64);
        var index = 0;

        while (index < input.Length)
        {
            var open = input.IndexOf("{{", index, StringComparison.Ordinal);
            if (open < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            var close = input.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            sb.Append(input, index, open - index);
            var key = input.Substring(open + 2, close - (open + 2)).Trim();
            if (tokens.TryGetValue(key, out var replacement))
            {
                sb.Append(jsonEscapeValues ? EscapeForJsonStringContent(replacement) : replacement);
            }
            else
            {
                sb.Append(input, open, (close + 2) - open);
            }

            index = close + 2;
        }

        return sb.ToString();
    }
}
