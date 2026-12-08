using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Extensions;

public sealed record ExtensionVariableContext(
    string SkillDir,
    string? PluginRoot = null,
    string? WorkspaceDir = null,
    string? SessionId = null,
    IReadOnlyDictionary<string, string>? ConfigValues = null,
    IReadOnlySet<string>? SecretConfigKeys = null);

/// <summary>
/// Resolves portable skill/plugin placeholders (${SKILL_DIR}, ${PLUGIN_ROOT}, ${WORKSPACE_DIR}, ${SESSION_ID},
/// whitelisted non-secret ${ENV:NAME}) for LLM-visible text while keeping ${CONFIG:key} secrets isolated
/// to child process environments.
/// </summary>
public static partial class ExtensionVariableResolver
{
    private static readonly HashSet<string> SafeEnvWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        "USERNAME",
        "USERPROFILE",
        "HOME",
        "OS",
        "COMPUTERNAME",
        "PROCESSOR_ARCHITECTURE",
        "USER",
        "LOGNAME",
        "LANG",
        "LC_ALL",
        "NUMBER_OF_PROCESSORS"
    };

    private static readonly string[] SecretNameFragments =
    [
        "SECRET",
        "TOKEN",
        "KEY",
        "PASSWORD",
        "PASSWD",
        "CREDENTIAL",
        "AUTH",
        "COOKIE",
        "PRIVATE"
    ];

    public static string ResolveForLlm(string text, ExtensionVariableContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        return PlaceholderRegex().Replace(text, match =>
        {
            var token = match.Groups[1].Value.Trim();

            if (string.Equals(token, "SKILL_DIR", StringComparison.Ordinal))
            {
                return ctx.SkillDir;
            }

            if (string.Equals(token, "PLUGIN_ROOT", StringComparison.Ordinal))
            {
                return string.IsNullOrWhiteSpace(ctx.PluginRoot) ? ctx.SkillDir : ctx.PluginRoot;
            }

            if (string.Equals(token, "WORKSPACE_DIR", StringComparison.Ordinal))
            {
                return ctx.WorkspaceDir ?? string.Empty;
            }

            if (string.Equals(token, "SESSION_ID", StringComparison.Ordinal))
            {
                return ctx.SessionId ?? string.Empty;
            }

            if (token.StartsWith("ENV:", StringComparison.OrdinalIgnoreCase))
            {
                var envName = token["ENV:".Length..].Trim();
                if (string.IsNullOrEmpty(envName))
                {
                    return "[REDACTED_ENV]";
                }

                if (IsSecretLikeName(envName) || !SafeEnvWhitelist.Contains(envName))
                {
                    return $"[REDACTED_ENV:{envName}]";
                }

                return Environment.GetEnvironmentVariable(envName) ?? string.Empty;
            }

            if (token.StartsWith("CONFIG:", StringComparison.OrdinalIgnoreCase))
            {
                var cfgKey = token["CONFIG:".Length..].Trim();
                return string.IsNullOrEmpty(cfgKey)
                    ? "[REDACTED_CONFIG]"
                    : $"[REDACTED_CONFIG:{cfgKey}]";
            }

            return match.Value;
        });
    }

    public static IReadOnlyDictionary<string, string> ResolveForProcessEnv(ExtensionVariableContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SKILL_DIR"] = ctx.SkillDir,
            ["PLUGIN_ROOT"] = string.IsNullOrWhiteSpace(ctx.PluginRoot) ? ctx.SkillDir : ctx.PluginRoot
        };

        if (!string.IsNullOrWhiteSpace(ctx.WorkspaceDir))
        {
            env["WORKSPACE_DIR"] = ctx.WorkspaceDir;
        }

        if (!string.IsNullOrWhiteSpace(ctx.SessionId))
        {
            env["SESSION_ID"] = ctx.SessionId;
        }

        if (ctx.ConfigValues is not null)
        {
            foreach (var (key, value) in ctx.ConfigValues)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    env[key] = value ?? string.Empty;
                }
            }
        }

        return env;
    }

    private static bool IsSecretLikeName(string name)
    {
        if (name.StartsWith("WORKFUNNY_", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var fragment in SecretNameFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\$\{([A-Za-z0-9_:\.\-]+)\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();
}
