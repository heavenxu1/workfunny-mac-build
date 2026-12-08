using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Agent;

/// <summary>
/// Generates concise, intent-focused session titles from user prompts, assistant replies,
/// and attachment names without consuming extra LLM tokens.
/// </summary>
public static partial class SmartSessionTitleGenerator
{
    private const int MaxTitleLength = 24;

    private static readonly HashSet<string> DefaultTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "New Chat",
        "新对话",
        "欢迎使用 WorkFunny Desktop",
        "临时对话",
        "临时会话",
        "Untitled"
    };

    private static readonly string[] LeadingFillerPrefixes =
    [
        "你好，", "你好,", "你好", "您好，", "您好,", "您好",
        "请问一下", "请问", "请帮我", "麻烦帮我", "麻烦",
        "可以帮我", "能不能帮我", "能不能", "你可以", "你能",
        "我想让你", "我想", "我需要", "帮我看一下", "帮我看下", "帮我看看",
        "帮我", "你再看看", "再看看", "哈哈，", "哈哈", "在吗，", "在吗",
        "就是", "那个", "这个", "hi,", "hello,"
    ];

    private static readonly string[] VagueQueries =
    [
        "看看", "帮我", "怎么", "为什么", "这是啥", "这是什么", "这个",
        "有啥用", "怎么办", "可以吗", "行吗", "对吗", "是吗"
    ];

    public static bool IsDefaultTitle(string? title)
        => string.IsNullOrWhiteSpace(title) || DefaultTitles.Contains(title.Trim());

    public static string Generate(
        string? userContent,
        string? assistantContent = null,
        IReadOnlyList<string>? attachmentNames = null)
    {
        var cleanedUser = CleanUserPrompt(userContent);
        var isVagueUser = IsVaguePrompt(cleanedUser);

        if (!string.IsNullOrWhiteSpace(cleanedUser) && !isVagueUser)
        {
            return FormatTitle(cleanedUser);
        }

        var assistantTopic = ExtractAssistantTopic(assistantContent);
        if (!string.IsNullOrWhiteSpace(assistantTopic))
        {
            return FormatTitle(assistantTopic);
        }

        if (!string.IsNullOrWhiteSpace(cleanedUser))
        {
            return FormatTitle(cleanedUser);
        }

        if (attachmentNames is { Count: > 0 })
        {
            var first = attachmentNames.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (!string.IsNullOrWhiteSpace(first))
            {
                var baseName = Path.GetFileNameWithoutExtension(first.Trim());
                if (!string.IsNullOrWhiteSpace(baseName))
                {
                    return FormatTitle($"{baseName} 分析");
                }
            }
            return "图片内容识别";
        }

        return "新对话";
    }

    internal static string CleanUserPrompt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        // Replace fenced code blocks with a compact marker.
        text = CodeFenceRegex().Replace(text, " ");
        // Extract filename/label from @[Type: name] or strip @[Quote]
        text = MentionTagRegex().Replace(text, m =>
        {
            var inner = m.Groups[1].Value.Trim();
            var colonIdx = inner.IndexOf(':');
            if (colonIdx >= 0 && colonIdx + 1 < inner.Length)
            {
                var label = inner[(colonIdx + 1)..].Trim();
                if (!inner.StartsWith("Quote", StringComparison.OrdinalIgnoreCase))
                {
                    return " " + Path.GetFileName(label) + " ";
                }
            }
            return " ";
        });
        // Strip long URLs to avoid blowing up titles.
        text = UrlRegex().Replace(text, " ");
        // Collapse line endings & spaces.
        text = WhitespaceRegex().Replace(text, " ").Trim();

        // Iteratively strip conversational filler prefixes.
        for (var pass = 0; pass < 4; pass++)
        {
            var changed = false;
            foreach (var prefix in LeadingFillerPrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = text[prefix.Length..].TrimStart(' ', '，', ',', '：', ':', '、', '。', '!');
                    changed = true;
                    break;
                }
            }
            if (!changed)
            {
                break;
            }
        }

        // Strip trailing modal particles and punctuation.
        text = text.TrimEnd(' ', '？', '?', '。', '！', '!', '，', ',', '、', ';', '；');
        foreach (var particle in new[] { "吗", "嘛", "呢", "啊", "呀", "吧", "哦", "哈" })
        {
            if (text.Length > 3 && text.EndsWith(particle, StringComparison.Ordinal))
            {
                text = text[..^particle.Length].TrimEnd(' ', '？', '?', '。', '！', '!');
                break;
            }
        }

        return text.Trim();
    }

    internal static bool IsVaguePrompt(string cleanedUser)
    {
        if (string.IsNullOrWhiteSpace(cleanedUser))
        {
            return true;
        }

        if (cleanedUser.Length <= 3)
        {
            return true;
        }

        return VagueQueries.Any(v => string.Equals(cleanedUser, v, StringComparison.OrdinalIgnoreCase));
    }

    internal static string ExtractAssistantTopic(string? assistantContent)
    {
        if (string.IsNullOrWhiteSpace(assistantContent))
        {
            return string.Empty;
        }

        var lines = assistantContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines.Take(15))
        {
            var line = rawLine.Trim();
            if (line.Length < 2 || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith('|'))
            {
                continue;
            }

            // Prefer Markdown headings (# / ## / ###).
            if (line.StartsWith('#'))
            {
                var heading = StripMarkdownInline(line.TrimStart('#', ' '));
                if (heading.Length >= 3)
                {
                    return heading;
                }
            }
        }

        // Fallback to first substantive non-meta line.
        foreach (var rawLine in lines.Take(8))
        {
            var line = StripMarkdownInline(rawLine.Trim());
            if (line.Length >= 4 && !line.StartsWith("---", StringComparison.Ordinal))
            {
                var sentenceEnd = line.IndexOfAny(['。', '！', '？', '.', '!', '?', '\n']);
                if (sentenceEnd >= 4)
                {
                    line = line[..sentenceEnd];
                }
                return line.Trim();
            }
        }

        return string.Empty;
    }

    private static string StripMarkdownInline(string text)
    {
        var cleaned = MarkdownInlineRegex().Replace(text, "$1");
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        return cleaned.Trim(' ', '：', ':', '-', '•', '·');
    }

    private static string FormatTitle(string text)
    {
        var normalized = WhitespaceRegex().Replace(text, " ").Trim();
        if (normalized.Length <= MaxTitleLength)
        {
            return normalized;
        }

        return $"{normalized[..MaxTitleLength].TrimEnd()}…";
    }

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.Compiled)]
    private static partial Regex CodeFenceRegex();

    [GeneratedRegex(@"@\[([^\]]+)\]", RegexOptions.Compiled)]
    private static partial Regex MentionTagRegex();

    [GeneratedRegex(@"https?://\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[*_`]+([^`*_]+)[*_`]+|\[(\d+)\]", RegexOptions.Compiled)]
    private static partial Regex MarkdownInlineRegex();
}
