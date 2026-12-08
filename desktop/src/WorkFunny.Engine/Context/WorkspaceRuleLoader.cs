using System.Text;
using System.Text.RegularExpressions;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Context;

public enum RuleLayer
{
    L1UserGlobal = 1,
    L2WorkspaceRoot = 2,
    L3ProjectConfig = 3,
    L4Subdirectory = 4
}

public sealed record LoadedRuleFile(
    RuleLayer Layer,
    string FilePath,
    string DisplayPath,
    string Content,
    int LineCount,
    int ByteCount,
    bool WasTruncated,
    IReadOnlyList<string> IncludedFiles);

public sealed record LoadedRulesResult(
    IReadOnlyList<LoadedRuleFile> Rules,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> BlockedIncludes);

public sealed record SubdirectoryRuleLoadResult(
    IReadOnlyList<LoadedRuleFile> NewlyLoadedRules,
    IReadOnlyList<string> NewlyVisitedDirectories,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> BlockedIncludes);

/// <summary>
/// Four-layer WORKFUNNY.md rule discovery and safe loader:
/// - Probe priority per directory: WORKFUNNY.md -> AGENTS.md -> CLAUDE.md
/// - L1: User global (%AppData%\WorkFunny\, injectable)
/// - L2: Workspace / repository root
/// - L3: Workspace .workfunny\ (and .workfunny\rules\*.md excluding *.local.md)
/// - L4: Lazy subdirectory rules loaded on demand when accessing a file under workspace
/// Enforces 200-line &amp; 12KB per-rule cap and safe @path expansion (max depth 3, cycle detection, symlink/path-escape blocking).
/// </summary>
public sealed class WorkspaceRuleLoader
{
    public const int MaxLinesPerRuleFile = 200;
    public const int MaxBytesPerRuleFile = 12 * 1024;
    public const int MaxIncludeDepth = 3;
    public const int MaxTotalIncludedFilesPerRule = 20;
    public const int MaxTotalExpandedBytesPerRule = 64 * 1024;

    private static readonly string[] SystemRootAliasBlockPrefixes =
    [
        "/etc/",
        "/var/",
        "/usr/",
        "/bin/",
        "/sbin/",
        "/tmp/",
        "/root/",
        "/home/",
        "/users/",
        "/system/",
        "/library/",
        "/private/",
        "/proc/",
        "/dev/",
        "/opt/",
        "/mnt/",
        "/windows/",
        "/program files/",
        "/programdata/"
    ];

    public static readonly IReadOnlyList<string> RuleFileProbeOrder =
    [
        "WORKFUNNY.md",
        "AGENTS.md",
        "CLAUDE.md"
    ];

    private static readonly Regex IncludeTokenRegex = new(
        @"(?<prefix>^|[ \t])@(?<path>[^\s`""<>|]+)",
        RegexOptions.Compiled);

    private readonly string _userGlobalDir;

    public WorkspaceRuleLoader(string? userGlobalDir = null)
    {
        _userGlobalDir = string.IsNullOrWhiteSpace(userGlobalDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WorkFunny")
            : Path.GetFullPath(userGlobalDir);
    }

    public string UserGlobalDirectory => _userGlobalDir;

    /// <summary>
    /// Loads L1 (user global), L2 (workspace root), and L3 (.workfunny / .workfunny/rules) rules
    /// suitable for freezing into Zone B.
    /// </summary>
    public LoadedRulesResult LoadBaselineRules(string? workspaceRoot)
    {
        var rules = new List<LoadedRuleFile>();
        var warnings = new List<string>();
        var blocked = new List<string>();
        var seenRuleFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // L1: User global directory
        if (Directory.Exists(_userGlobalDir))
        {
            var canonicalL1Root = SafeCanonicalizeDirectory(_userGlobalDir);
            if (canonicalL1Root is null)
            {
                warnings.Add($"Failed to safely canonicalize user global rule directory '{_userGlobalDir}'.");
            }
            else
            {
                var l1File = ProbeRuleFileInDirectory(canonicalL1Root);
                if (l1File is not null && seenRuleFiles.Add(l1File))
                {
                    var loaded = LoadRuleFileWithIncludes(
                        RuleLayer.L1UserGlobal,
                        l1File,
                        canonicalL1Root,
                        displayBaseDir: canonicalL1Root,
                        warnings,
                        blocked);
                    if (loaded is not null)
                    {
                        rules.Add(loaded);
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return new LoadedRulesResult(rules, warnings, blocked);
        }

        var canonicalWorkspace = SafeCanonicalizeDirectory(workspaceRoot);
        if (canonicalWorkspace is null)
        {
            warnings.Add($"Failed to safely canonicalize workspace directory '{workspaceRoot}'.");
            return new LoadedRulesResult(rules, warnings, blocked);
        }

        // L2: Workspace / repository root
        var l2File = ProbeRuleFileInDirectory(canonicalWorkspace);
        if (l2File is not null && seenRuleFiles.Add(l2File))
        {
            var loaded = LoadRuleFileWithIncludes(
                RuleLayer.L2WorkspaceRoot,
                l2File,
                canonicalWorkspace,
                displayBaseDir: canonicalWorkspace,
                warnings,
                blocked);
            if (loaded is not null)
            {
                rules.Add(loaded);
            }
        }

        // L3: .workfunny\ and .workfunny\rules\
        var dotWorkFunnyDir = Path.Combine(canonicalWorkspace, ".workfunny");
        if (Directory.Exists(dotWorkFunnyDir))
        {
            var canonicalDotDir = SafeCanonicalizeDirectory(dotWorkFunnyDir);
            if (canonicalDotDir is null)
            {
                warnings.Add($"Failed to safely canonicalize '.workfunny' directory '{dotWorkFunnyDir}'.");
            }
            else if (PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalDotDir))
            {
                var l3Probe = ProbeRuleFileInDirectory(canonicalDotDir);
                if (l3Probe is not null && seenRuleFiles.Add(l3Probe))
                {
                    var loaded = LoadRuleFileWithIncludes(
                        RuleLayer.L3ProjectConfig,
                        l3Probe,
                        canonicalWorkspace,
                        displayBaseDir: canonicalWorkspace,
                        warnings,
                        blocked);
                    if (loaded is not null)
                    {
                        rules.Add(loaded);
                    }
                }

                var rulesSubDir = Path.Combine(canonicalDotDir, "rules");
                if (Directory.Exists(rulesSubDir))
                {
                    var canonicalRulesSubDir = SafeCanonicalizeDirectory(rulesSubDir);
                    if (canonicalRulesSubDir is null)
                    {
                        warnings.Add($"Failed to safely canonicalize '.workfunny/rules' directory '{rulesSubDir}'.");
                    }
                    else if (PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalRulesSubDir))
                    {
                        // Probe standard filenames first, then additional *.md (excluding Hookify *.local.md)
                        var extraMdFiles = Directory.EnumerateFiles(canonicalRulesSubDir, "*.md", SearchOption.TopDirectoryOnly)
                            .Where(f => !f.EndsWith(".local.md", StringComparison.OrdinalIgnoreCase))
                            .OrderBy(f => GetProbePriority(Path.GetFileName(f)))
                            .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        foreach (var mdFile in extraMdFiles)
                        {
                            var canonicalFile = SafeCanonicalizeFile(mdFile);
                            if (canonicalFile is null ||
                                !PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalFile) ||
                                !seenRuleFiles.Add(canonicalFile))
                            {
                                continue;
                            }

                            var loaded = LoadRuleFileWithIncludes(
                                RuleLayer.L3ProjectConfig,
                                canonicalFile,
                                canonicalWorkspace,
                                displayBaseDir: canonicalWorkspace,
                                warnings,
                                blocked);
                            if (loaded is not null)
                            {
                                rules.Add(loaded);
                            }
                        }
                    }
                }
            }
        }

        return new LoadedRulesResult(rules, warnings, blocked);
    }

    /// <summary>
    /// Lazily discovers and loads L4 subdirectory rule files along the path from workspaceRoot
    /// down to the targetFilePath's directory, skipping any directories present in <paramref name="alreadyLoadedDirs"/>.
    /// </summary>
    public SubdirectoryRuleLoadResult LoadSubdirectoryRulesForPath(
        string workspaceRoot,
        string targetFilePath,
        ISet<string>? alreadyLoadedDirs = null)
    {
        var newlyLoaded = new List<LoadedRuleFile>();
        var newlyVisitedDirs = new List<string>();
        var warnings = new List<string>();
        var blocked = new List<string>();

        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            string.IsNullOrWhiteSpace(targetFilePath) ||
            !Directory.Exists(workspaceRoot))
        {
            return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
        }

        var canonicalWorkspace = SafeCanonicalizeDirectory(workspaceRoot);
        if (canonicalWorkspace is null)
        {
            warnings.Add($"Failed to safely canonicalize workspace directory '{workspaceRoot}'.");
            return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
        }

        string resolvedTarget;
        try
        {
            resolvedTarget = ResolvePathInsideRoot(canonicalWorkspace, targetFilePath);
        }
        catch (UnauthorizedAccessException ex)
        {
            warnings.Add(ex.Message);
            return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
        }

        var targetDir = Directory.Exists(resolvedTarget)
            ? resolvedTarget
            : Path.GetDirectoryName(resolvedTarget);

        if (string.IsNullOrWhiteSpace(targetDir) ||
            !PermissionGuard.IsInsideDirectory(canonicalWorkspace, targetDir))
        {
            return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
        }

        var relativeDir = Path.GetRelativePath(canonicalWorkspace, targetDir);
        if (string.IsNullOrWhiteSpace(relativeDir) || relativeDir == ".")
        {
            return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
        }

        var segments = relativeDir.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var dotWorkFunnyDir = Path.Combine(canonicalWorkspace, ".workfunny");
        var current = canonicalWorkspace;
        foreach (var seg in segments)
        {
            if (seg is "." or ".." || string.Equals(seg, ".workfunny", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.GetFullPath(Path.Combine(current, seg));
            if (!Directory.Exists(current))
            {
                break;
            }

            var canonicalCurrent = SafeCanonicalizeDirectory(current);
            if (canonicalCurrent is null || !PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalCurrent))
            {
                warnings.Add($"Subdirectory '{current}' resolves outside workspace root '{canonicalWorkspace}' or cannot be canonicalized.");
                break;
            }

            // Skip .workfunny and everything under it (e.g. .workfunny/rules, already covered by L3)
            if (string.Equals(Path.GetFileName(canonicalCurrent), ".workfunny", StringComparison.OrdinalIgnoreCase) ||
                PermissionGuard.IsInsideDirectory(dotWorkFunnyDir, canonicalCurrent))
            {
                break;
            }

            if (alreadyLoadedDirs is not null && alreadyLoadedDirs.Contains(canonicalCurrent))
            {
                continue;
            }

            alreadyLoadedDirs?.Add(canonicalCurrent);
            newlyVisitedDirs.Add(canonicalCurrent);

            var ruleFile = ProbeRuleFileInDirectory(canonicalCurrent);
            if (ruleFile is not null)
            {
                var loaded = LoadRuleFileWithIncludes(
                    RuleLayer.L4Subdirectory,
                    ruleFile,
                    canonicalWorkspace,
                    displayBaseDir: canonicalWorkspace,
                    warnings,
                    blocked);
                if (loaded is not null)
                {
                    newlyLoaded.Add(loaded);
                }
            }
        }

        return new SubdirectoryRuleLoadResult(newlyLoaded, newlyVisitedDirs, warnings, blocked);
    }

    public static IReadOnlyList<string> FormatForZoneB(LoadedRulesResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Rules.Count == 0)
        {
            return Array.Empty<string>();
        }

        var formatted = new List<string>(result.Rules.Count);
        foreach (var rule in result.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Content))
            {
                continue;
            }

            var layerTag = rule.Layer switch
            {
                RuleLayer.L1UserGlobal => "L1:UserGlobal",
                RuleLayer.L2WorkspaceRoot => "L2:WorkspaceRoot",
                RuleLayer.L3ProjectConfig => "L3:ProjectConfig",
                RuleLayer.L4Subdirectory => "L4:Subdirectory",
                _ => "Rule"
            };

            formatted.Add($"### [{layerTag}] {rule.DisplayPath}\n{rule.Content.TrimEnd()}");
        }

        return formatted;
    }

    public static string FormatForZoneBText(LoadedRulesResult result)
    {
        var items = FormatForZoneB(result);
        return items.Count == 0 ? string.Empty : string.Join("\n\n", items);
    }

    public static string FormatForZoneD(IReadOnlyList<LoadedRuleFile> subdirectoryRules)
    {
        if (subdirectoryRules is null || subdirectoryRules.Count == 0)
        {
            return string.Empty;
        }

        var valid = subdirectoryRules.Where(r => !string.IsNullOrWhiteSpace(r.Content)).ToList();
        if (valid.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<subdirectory_rules>");
        foreach (var rule in valid)
        {
            sb.AppendLine($"### [L4:Subdirectory] {rule.DisplayPath}");
            sb.AppendLine(rule.Content.TrimEnd());
        }
        sb.Append("</subdirectory_rules>");
        return sb.ToString();
    }

    private sealed class ExpansionBudget
    {
        public int ExpandedFiles;
        public int AccumulatedBytes;
    }

    private LoadedRuleFile? LoadRuleFileWithIncludes(
        RuleLayer layer,
        string canonicalRuleFilePath,
        string canonicalAllowedRoot,
        string displayBaseDir,
        List<string> warnings,
        List<string> blockedIncludes)
    {
        if (!File.Exists(canonicalRuleFilePath))
        {
            return null;
        }

        var activeStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var includedFiles = new List<string>();
        var budget = new ExpansionBudget();
        var anyTruncated = false;

        var expanded = ExpandFileRecursive(
            canonicalRuleFilePath,
            canonicalAllowedRoot,
            depth: 0,
            activeStack,
            includedFiles,
            warnings,
            blockedIncludes,
            budget,
            ref anyTruncated);

        var (cappedContent, lineCount, byteCount, finalTruncated) = EnforceRuleCaps(expanded);
        var displayPath = ComputeDisplayPath(displayBaseDir, canonicalRuleFilePath);

        return new LoadedRuleFile(
            Layer: layer,
            FilePath: canonicalRuleFilePath,
            DisplayPath: displayPath,
            Content: cappedContent,
            LineCount: lineCount,
            ByteCount: byteCount,
            WasTruncated: anyTruncated || finalTruncated,
            IncludedFiles: includedFiles);
    }

    private string ExpandFileRecursive(
        string canonicalFilePath,
        string canonicalAllowedRoot,
        int depth,
        HashSet<string> activeStack,
        List<string> includedFiles,
        List<string> warnings,
        List<string> blockedIncludes,
        ExpansionBudget budget,
        ref bool anyTruncated)
    {
        if (!activeStack.Add(canonicalFilePath))
        {
            var cycleMsg = $"[include skipped: cycle detected for '{Path.GetFileName(canonicalFilePath)}']";
            warnings.Add(cycleMsg);
            return cycleMsg;
        }

        try
        {
            var remainingBudgetBytes = Math.Max(0, MaxTotalExpandedBytesPerRule - budget.AccumulatedBytes);
            var maxReadBytes = Math.Min(MaxBytesPerRuleFile, remainingBudgetBytes);
            var rawText = ReadFileCappedForExpansion(canonicalFilePath, maxReadBytes, out var rawTruncated);
            budget.AccumulatedBytes += Encoding.UTF8.GetByteCount(rawText);
            if (rawTruncated)
            {
                anyTruncated = true;
            }

            var fileDir = Path.GetDirectoryName(canonicalFilePath) ?? canonicalAllowedRoot;
            var lines = rawText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var sb = new StringBuilder();
            var inFence = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmedStart = line.TrimStart();
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal) ||
                    trimmedStart.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    AppendLineWithNewline(sb, line, i < lines.Length - 1);
                    continue;
                }

                if (inFence)
                {
                    AppendLineWithNewline(sb, line, i < lines.Length - 1);
                    continue;
                }

                var expandedLine = ProcessLineIncludes(
                    line,
                    fileDir,
                    canonicalAllowedRoot,
                    depth,
                    activeStack,
                    includedFiles,
                    warnings,
                    blockedIncludes,
                    budget,
                    ref anyTruncated);

                AppendLineWithNewline(sb, expandedLine, i < lines.Length - 1);
            }

            return sb.ToString();
        }
        finally
        {
            activeStack.Remove(canonicalFilePath);
        }
    }

    private string ProcessLineIncludes(
        string line,
        string currentFileDir,
        string canonicalAllowedRoot,
        int depth,
        HashSet<string> activeStack,
        List<string> includedFiles,
        List<string> warnings,
        List<string> blockedIncludes,
        ExpansionBudget budget,
        ref bool anyTruncated)
    {
        var matches = IncludeTokenRegex.Matches(line);
        if (matches.Count == 0)
        {
            return line;
        }

        var sb = new StringBuilder();
        var cursor = 0;

        foreach (Match match in matches)
        {
            var prefixGroup = match.Groups["prefix"];
            var pathGroup = match.Groups["path"];

            sb.Append(line, cursor, match.Index - cursor);
            sb.Append(prefixGroup.Value);

            var rawToken = pathGroup.Value;
            var candidateRel = TrimTrailingInlinePunctuation(rawToken);
            var trailingPunct = rawToken[candidateRel.Length..];

            var resolution = TryResolveIncludeTarget(
                currentFileDir,
                canonicalAllowedRoot,
                candidateRel,
                out var resolvedCanonicalFile,
                out var blockReason);

            if (resolution == IncludeResolution.Blocked)
            {
                var blockedRecord = $"@{candidateRel} ({blockReason})";
                blockedIncludes.Add(blockedRecord);
                warnings.Add($"Blocked @path include '{candidateRel}': {blockReason}");
                sb.Append($"[include blocked: {blockReason}]").Append(trailingPunct);
            }
            else if (resolution == IncludeResolution.NotFound)
            {
                // Preserve literal token when no matching file exists and no security violation occurred.
                sb.Append('@').Append(rawToken);
            }
            else
            {
                // Resolved existing file inside canonicalAllowedRoot
                if (activeStack.Contains(resolvedCanonicalFile!))
                {
                    var cycleWarning = $"Cycle detected including '@{candidateRel}'";
                    warnings.Add(cycleWarning);
                    blockedIncludes.Add($"@{candidateRel} (cycle)");
                    sb.Append($"[include skipped: cycle detected for '@{candidateRel}']").Append(trailingPunct);
                }
                else if (depth >= MaxIncludeDepth)
                {
                    var depthWarning = $"Max include depth ({MaxIncludeDepth}) reached for '@{candidateRel}'";
                    warnings.Add(depthWarning);
                    blockedIncludes.Add($"@{candidateRel} (max_depth_{MaxIncludeDepth})");
                    sb.Append($"[include skipped: max depth {MaxIncludeDepth} reached for '@{candidateRel}']").Append(trailingPunct);
                }
                else if (budget.ExpandedFiles >= MaxTotalIncludedFilesPerRule)
                {
                    var budgetWarning = $"Max include file budget ({MaxTotalIncludedFilesPerRule}) reached for '@{candidateRel}'";
                    warnings.Add(budgetWarning);
                    blockedIncludes.Add($"@{candidateRel} (max_include_files_{MaxTotalIncludedFilesPerRule})");
                    anyTruncated = true;
                    sb.Append($"[include skipped: max include file budget {MaxTotalIncludedFilesPerRule} reached for '@{candidateRel}']").Append(trailingPunct);
                }
                else if (budget.AccumulatedBytes >= MaxTotalExpandedBytesPerRule)
                {
                    var byteWarning = $"Max expanded byte budget ({MaxTotalExpandedBytesPerRule} bytes) reached for '@{candidateRel}'";
                    warnings.Add(byteWarning);
                    blockedIncludes.Add($"@{candidateRel} (max_expanded_bytes_{MaxTotalExpandedBytesPerRule})");
                    anyTruncated = true;
                    sb.Append($"[include skipped: max expanded byte budget {MaxTotalExpandedBytesPerRule} reached for '@{candidateRel}']").Append(trailingPunct);
                }
                else
                {
                    budget.ExpandedFiles++;
                    includedFiles.Add(resolvedCanonicalFile!);
                    var childText = ExpandFileRecursive(
                        resolvedCanonicalFile!,
                        canonicalAllowedRoot,
                        depth + 1,
                        activeStack,
                        includedFiles,
                        warnings,
                        blockedIncludes,
                        budget,
                        ref anyTruncated);

                    sb.Append(childText.TrimEnd('\r', '\n')).Append(trailingPunct);
                }
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < line.Length)
        {
            sb.Append(line, cursor, line.Length - cursor);
        }

        return sb.ToString();
    }

    private enum IncludeResolution
    {
        ResolvedFile,
        NotFound,
        Blocked
    }

    private static IncludeResolution TryResolveIncludeTarget(
        string currentFileDir,
        string canonicalAllowedRoot,
        string includePath,
        out string? resolvedCanonicalFile,
        out string blockReason)
    {
        resolvedCanonicalFile = null;
        blockReason = string.Empty;

        if (string.IsNullOrWhiteSpace(includePath))
        {
            blockReason = "empty include path";
            return IncludeResolution.Blocked;
        }

        if (includePath.IndexOf('\0') >= 0)
        {
            blockReason = "null byte in path";
            return IncludeResolution.Blocked;
        }

        // Preserve frontend module path aliases (e.g. @/components/Button.vue) literally without blocking.
        if (IsFrontendPathAlias(includePath))
        {
            return IncludeResolution.NotFound;
        }

        var normalizedInput = includePath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

        // Block rooted paths, UNC paths, and drive specifiers
        if (normalizedInput.StartsWith(Path.DirectorySeparatorChar) ||
            Path.IsPathRooted(normalizedInput) ||
            Path.IsPathFullyQualified(normalizedInput) ||
            normalizedInput.Contains(':', StringComparison.Ordinal))
        {
            blockReason = "absolute or rooted path escapes allowed root";
            return IncludeResolution.Blocked;
        }

        var combined = Path.GetFullPath(Path.Combine(currentFileDir, normalizedInput));
        if (!PermissionGuard.IsInsideDirectory(canonicalAllowedRoot, combined))
        {
            blockReason = "path traversal escapes allowed root";
            return IncludeResolution.Blocked;
        }

        // Walk segments from canonicalAllowedRoot down to combined, resolving reparse points / symlinks / junctions.
        try
        {
            var relFromRoot = Path.GetRelativePath(canonicalAllowedRoot, combined);
            var segments = relFromRoot.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0)
            {
                blockReason = "include target cannot be root directory";
                return IncludeResolution.Blocked;
            }

            var current = canonicalAllowedRoot;
            for (var i = 0; i < segments.Length; i++)
            {
                var seg = segments[i];
                if (seg is "." or "..")
                {
                    blockReason = "invalid traversal segment";
                    return IncludeResolution.Blocked;
                }

                var next = Path.GetFullPath(Path.Combine(current, seg));
                if (!PermissionGuard.IsInsideDirectory(canonicalAllowedRoot, next))
                {
                    blockReason = "resolved segment escapes allowed root";
                    return IncludeResolution.Blocked;
                }

                if (Directory.Exists(next))
                {
                    var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                    if (resolved is not null)
                    {
                        if (!PermissionGuard.IsInsideDirectory(canonicalAllowedRoot, resolved))
                        {
                            blockReason = $"symlink/junction '{next}' escapes allowed root to '{resolved}'";
                            return IncludeResolution.Blocked;
                        }
                        current = resolved;
                        continue;
                    }
                }
                else if (File.Exists(next))
                {
                    var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                    if (resolved is not null)
                    {
                        if (!PermissionGuard.IsInsideDirectory(canonicalAllowedRoot, resolved))
                        {
                            blockReason = $"symlink '{next}' escapes allowed root to '{resolved}'";
                            return IncludeResolution.Blocked;
                        }
                        current = resolved;
                        continue;
                    }
                }
                else if (HasReparsePointAttribute(next))
                {
                    blockReason = $"unresolvable reparse point at '{next}'";
                    return IncludeResolution.Blocked;
                }
                else
                {
                    return IncludeResolution.NotFound;
                }

                current = next;
            }

            if (!PermissionGuard.IsInsideDirectory(canonicalAllowedRoot, current))
            {
                blockReason = "final resolved path escapes allowed root";
                return IncludeResolution.Blocked;
            }

            if (!File.Exists(current))
            {
                return IncludeResolution.NotFound;
            }

            if (new SafePathResolver().TryGetL0ForbiddenReason(current, out var l0Reason))
            {
                blockReason = l0Reason;
                return IncludeResolution.Blocked;
            }

            resolvedCanonicalFile = current;
            return IncludeResolution.ResolvedFile;
        }
        catch (UnauthorizedAccessException ex)
        {
            blockReason = ex.Message;
            return IncludeResolution.Blocked;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            blockReason = ex.Message;
            return IncludeResolution.Blocked;
        }
    }

    private static string ResolvePathInsideRoot(string canonicalRoot, string targetFilePath)
    {
        var trimmed = targetFilePath.Trim();
        var candidate = Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(canonicalRoot, trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));

        if (!PermissionGuard.IsInsideDirectory(canonicalRoot, candidate))
        {
            throw new UnauthorizedAccessException(
                $"Target path '{targetFilePath}' is outside workspace root '{canonicalRoot}'.");
        }

        var rel = Path.GetRelativePath(canonicalRoot, candidate);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return canonicalRoot;
        }

        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = canonicalRoot;

        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                throw new UnauthorizedAccessException($"Target path '{targetFilePath}' contains invalid traversal segment.");
            }

            var next = Path.GetFullPath(Path.Combine(current, part));
            if (Directory.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Directory symlink/junction '{next}' escapes workspace root '{canonicalRoot}'.");
                    }
                    current = resolved;
                    continue;
                }
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"File symlink '{next}' escapes workspace root '{canonicalRoot}'.");
                    }
                    current = resolved;
                    continue;
                }
            }
            else if (HasReparsePointAttribute(next))
            {
                throw new UnauthorizedAccessException($"Unresolvable reparse point at '{next}'.");
            }

            current = next;
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalRoot, current))
        {
            throw new UnauthorizedAccessException($"Resolved path '{current}' escapes workspace root '{canonicalRoot}'.");
        }

        return current;
    }

    private static string ReadFileCappedForExpansion(string filePath, int maxBytes, out bool wasTruncated)
    {
        var effectiveMaxBytes = Math.Clamp(maxBytes, 0, MaxBytesPerRuleFile);
        if (effectiveMaxBytes == 0)
        {
            wasTruncated = true;
            return string.Empty;
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var sb = new StringBuilder();
        var buffer = new char[4096];
        var totalLines = 1;
        var approxUtf8Bytes = 0;
        var hitReadCap = false;

        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == '\n')
                {
                    totalLines++;
                }
            }

            sb.Append(buffer, 0, read);
            approxUtf8Bytes += Encoding.UTF8.GetByteCount(buffer, 0, read);

            if (approxUtf8Bytes > effectiveMaxBytes || totalLines > MaxLinesPerRuleFile)
            {
                hitReadCap = true;
                break;
            }
        }

        var (capped, _, _, truncated) = EnforceRuleCaps(sb.ToString());
        if (Encoding.UTF8.GetByteCount(capped) > effectiveMaxBytes)
        {
            capped = TruncateUtf8Safe(capped, effectiveMaxBytes);
            hitReadCap = true;
        }

        wasTruncated = hitReadCap || truncated;
        return capped;
    }

    private static bool IsFrontendPathAlias(string includePath)
    {
        var trimmed = includePath.Trim();
        if (!trimmed.StartsWith('/') ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        foreach (var prefix in SystemRootAliasBlockPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        try
        {
            if (File.Exists(trimmed))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    internal static (string Content, int LineCount, int ByteCount, bool WasTruncated) EnforceRuleCaps(string content)
    {
        const string marker = "... [TRUNCATED: exceeded 200 lines / 12KB rule cap]";

        var normalized = (content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var rawBytes = Encoding.UTF8.GetByteCount(normalized);

        if (rawLines.Length <= MaxLinesPerRuleFile && rawBytes <= MaxBytesPerRuleFile)
        {
            return (normalized, rawLines.Length, rawBytes, false);
        }

        // First cap by line count (leaving room for marker line if needed)
        var workingLines = rawLines.Length > MaxLinesPerRuleFile
            ? rawLines.Take(MaxLinesPerRuleFile - 1).ToList()
            : rawLines.ToList();

        var candidate = string.Join('\n', workingLines);
        var markerReserve = Encoding.UTF8.GetByteCount("\n" + marker);
        var maxContentBytes = Math.Max(0, MaxBytesPerRuleFile - markerReserve);

        while (Encoding.UTF8.GetByteCount(candidate) > maxContentBytes && workingLines.Count > 0)
        {
            if (workingLines.Count == 1)
            {
                // Single huge line: trim by UTF-8 bytes without splitting surrogate pairs
                workingLines[0] = TruncateUtf8Safe(workingLines[0], maxContentBytes);
                candidate = workingLines[0];
                break;
            }

            workingLines.RemoveAt(workingLines.Count - 1);
            candidate = string.Join('\n', workingLines);
        }

        var finalText = string.IsNullOrEmpty(candidate)
            ? marker
            : $"{candidate}\n{marker}";

        // Final safety check on byte cap
        if (Encoding.UTF8.GetByteCount(finalText) > MaxBytesPerRuleFile)
        {
            finalText = TruncateUtf8Safe(finalText, MaxBytesPerRuleFile);
        }

        var finalLineCount = finalText.Split('\n').Length;
        var finalByteCount = Encoding.UTF8.GetByteCount(finalText);
        return (finalText, finalLineCount, finalByteCount, true);
    }

    private static string TruncateUtf8Safe(string text, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var len = maxBytes;
        while (len > 0 && (bytes[len] & 0b1100_0000) == 0b1000_0000)
        {
            len--;
        }

        return Encoding.UTF8.GetString(bytes, 0, len);
    }

    private static string? ProbeRuleFileInDirectory(string canonicalDir)
    {
        foreach (var fileName in RuleFileProbeOrder)
        {
            var candidate = Path.Combine(canonicalDir, fileName);
            if (File.Exists(candidate))
            {
                var canonicalFile = SafeCanonicalizeFile(candidate);
                if (canonicalFile is not null && PermissionGuard.IsInsideDirectory(canonicalDir, canonicalFile))
                {
                    return canonicalFile;
                }
            }
        }

        return null;
    }

    private static int GetProbePriority(string fileName)
    {
        for (var i = 0; i < RuleFileProbeOrder.Count; i++)
        {
            if (string.Equals(fileName, RuleFileProbeOrder[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return RuleFileProbeOrder.Count;
    }

    private static string? SafeCanonicalizeDirectory(string dirPath)
    {
        try
        {
            return SkillAssetPathGuard.CanonicalizeExistingPath(dirPath);
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeCanonicalizeFile(string filePath)
    {
        try
        {
            return SkillAssetPathGuard.CanonicalizeExistingPath(filePath);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveLinkIfReparsePoint(FileSystemInfo fsi)
    {
        var isReparse = (fsi.Attributes & FileAttributes.ReparsePoint) != 0 || fsi.LinkTarget is not null;
        if (!isReparse)
        {
            return null;
        }

        try
        {
            var resolved = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                return StripDevicePrefix(Path.GetFullPath(resolved.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"Failed to resolve symlink/junction '{fsi.FullName}'.", ex);
        }

        if (!string.IsNullOrWhiteSpace(fsi.LinkTarget))
        {
            var rawTarget = StripDevicePrefix(fsi.LinkTarget);
            if (Path.IsPathRooted(rawTarget))
            {
                return Path.GetFullPath(rawTarget);
            }

            var parent = Path.GetDirectoryName(fsi.FullName) ?? string.Empty;
            return Path.GetFullPath(Path.Combine(parent, rawTarget));
        }

        if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"Unresolvable reparse point at '{fsi.FullName}'.");
        }

        return null;
    }

    private static string StripDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[@"\\?\UNC\".Length..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }

    private static string TrimTrailingInlinePunctuation(string token)
    {
        var end = token.Length;
        while (end > 0 && token[end - 1] is ',' or ';' or ')' or ']' or '\'' or '.')
        {
            // Keep '.' if it is part of ".." or "." at start like "./" or "../"
            if (token[end - 1] == '.' && end >= 2 && token[end - 2] == '.')
            {
                break;
            }
            if (token[end - 1] == '.' && end == 1)
            {
                break;
            }
            end--;
        }
        return token[..end];
    }

    private static string ComputeDisplayPath(string baseDir, string fullFilePath)
    {
        try
        {
            var rel = Path.GetRelativePath(baseDir, fullFilePath).Replace('\\', '/');
            return rel;
        }
        catch
        {
            return Path.GetFileName(fullFilePath);
        }
    }

    private static void AppendLineWithNewline(StringBuilder sb, string line, bool appendNewline)
    {
        sb.Append(line);
        if (appendNewline)
        {
            sb.Append('\n');
        }
    }
}
