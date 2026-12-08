using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Tools;

internal sealed class GitIgnoreMatcher
{
    private static readonly HashSet<string> AlwaysIgnored = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs"
    };

    private readonly List<Regex> _patterns = [];

    private GitIgnoreMatcher(IEnumerable<string> rawLines)
    {
        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith('!'))
            {
                continue;
            }

            line = line.TrimEnd('/');
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var anchored = line.StartsWith('/');
            line = line.TrimStart('/');
            if (line.StartsWith("**/"))
            {
                line = line[3..];
                anchored = false;
            }

            var escaped = Regex.Escape(line)
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", "[^/]");

            var pattern = anchored
                ? $"^{escaped}(/.*)?$"
                : $"(^|.*/){escaped}(/.*)?$";

            _patterns.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
        }
    }

    public static GitIgnoreMatcher Load(string workspaceRoot)
    {
        var gitignorePath = Path.Combine(workspaceRoot, ".gitignore");
        if (!File.Exists(gitignorePath))
        {
            return new GitIgnoreMatcher([]);
        }

        try
        {
            return new GitIgnoreMatcher(File.ReadAllLines(gitignorePath));
        }
        catch
        {
            return new GitIgnoreMatcher([]);
        }
    }

    public bool IsIgnored(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => AlwaysIgnored.Contains(s)))
        {
            return true;
        }

        return _patterns.Any(rx => rx.IsMatch(normalized));
    }
}
