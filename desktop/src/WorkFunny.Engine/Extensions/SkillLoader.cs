using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Extensions;

public sealed record SkillMetadata(
    string Name,
    string Description,
    string FilePath,
    string SkillDir,
    string Location,
    IReadOnlyList<string> AllowedTools,
    string Context,
    string? Model,
    bool DisableModelInvocation,
    IReadOnlyDictionary<string, object?>? Hooks,
    string? HooksJson,
    string Body);

public sealed record SkillLoadResult(
    string Name,
    string Description,
    string Content,
    string SkillDir,
    string Context,
    IReadOnlyList<string> AllowedTools,
    string? Model,
    IReadOnlyList<string> References,
    IReadOnlyList<string> Templates,
    IReadOnlyList<string> Scripts,
    string? CopiedToPath = null,
    long? CopiedBytes = null)
{
    public bool IsFork => string.Equals(Context, "fork", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Loads, parses, caches, and persists SKILL.md files under %AppData%\WorkFunny\skills\&lt;name&gt;\SKILL.md
/// and optional workspace &lt;workspaceRoot&gt;\.workfunny\skills\&lt;name&gt;\SKILL.md (workspace overrides user).
/// </summary>
public sealed partial class SkillLoader : IDisposable
{
    public const int MaxReferenceOutputChars = 12_000;
    private const int HotReloadDebounceMs = 250;

    private static readonly HashSet<string> BinaryTemplateExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".pdf", ".zip", ".7z", ".tar", ".gz",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".bin", ".exe", ".dll"
    };

    private readonly string _skillsRoot;
    private readonly object _sync = new();

    private string? _workspaceSkillsRoot;
    private IReadOnlyList<SkillMetadata>? _cachedSkills;
    private bool _cacheDirty = true;
    private bool _hotReloadEnabled;
    private bool _hotReloadDegraded;
    private bool _disposed;
    private FileSystemWatcher? _userWatcher;
    private FileSystemWatcher? _workspaceWatcher;
    private Timer? _debounceTimer;

    static SkillLoader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public SkillLoader(string? skillsRoot = null, string? workspaceRoot = null)
    {
        _skillsRoot = string.IsNullOrWhiteSpace(skillsRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny", "skills")
            : skillsRoot;

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            _workspaceSkillsRoot = ResolveWorkspaceSkillsDir(workspaceRoot);
        }
    }

    public string SkillsRoot => _skillsRoot;

    public string? WorkspaceSkillsRoot
    {
        get
        {
            lock (_sync)
            {
                return _workspaceSkillsRoot;
            }
        }
    }

    public event Action? SkillsReloaded;

    public void SetWorkspaceRoot(string? workspaceRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var nextWorkspaceSkills = string.IsNullOrWhiteSpace(workspaceRoot)
            ? null
            : ResolveWorkspaceSkillsDir(workspaceRoot);

        FileSystemWatcher? retired = null;
        FileSystemWatcher? started = null;
        lock (_sync)
        {
            if (string.Equals(_workspaceSkillsRoot, nextWorkspaceSkills, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _workspaceSkillsRoot = nextWorkspaceSkills;
            _cacheDirty = true;

            if (_hotReloadEnabled)
            {
                retired = DetachWatcher(ref _workspaceWatcher);
                started = CreateWatcherIfExists(_workspaceSkillsRoot);
                _workspaceWatcher = started;
            }
        }

        ReleaseWatcher(retired);
        StartWatcher(started);
    }

    public void EnableHotReload()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        FileSystemWatcher? userWatcher = null;
        FileSystemWatcher? workspaceWatcher = null;
        lock (_sync)
        {
            if (_hotReloadEnabled)
            {
                return;
            }

            _hotReloadEnabled = true;
            _debounceTimer ??= new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            Directory.CreateDirectory(_skillsRoot);
            userWatcher = CreateWatcherIfExists(_skillsRoot);
            workspaceWatcher = CreateWatcherIfExists(_workspaceSkillsRoot);
            _userWatcher = userWatcher;
            _workspaceWatcher = workspaceWatcher;
        }

        StartWatcher(userWatcher);
        StartWatcher(workspaceWatcher);
    }

    public void Refresh()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            _cacheDirty = true;
            _cachedSkills = LoadAllSkillsLocked();
            _cacheDirty = false;
        }
    }

    public IReadOnlyList<SkillMetadata> ListSkillMetadata()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (!_hotReloadEnabled || _cacheDirty || _cachedSkills is null)
            {
                _cachedSkills = LoadAllSkillsLocked();
                _cacheDirty = false;
            }

            return _cachedSkills;
        }
    }

    public SkillMetadata? GetSkillMetadata(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();
        var all = ListSkillMetadata();
        var exact = all.FirstOrDefault(s => string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var slug = SanitizeFolderName(trimmed);
        var bySlug = all.FirstOrDefault(s =>
            string.Equals(Path.GetFileName(s.SkillDir), slug, StringComparison.OrdinalIgnoreCase));
        if (bySlug is not null)
        {
            return bySlug;
        }

        return BuiltInSystemSkills.TryGet(trimmed);
    }

    public IReadOnlyList<SkillSummaryDto> ListSkills()
    {
        return ListSkillMetadata()
            .Select(s => new SkillSummaryDto(
                s.Name,
                s.Description,
                s.FilePath,
                s.Location,
                s.DisableModelInvocation,
                s.Context,
                s.Model,
                s.AllowedTools))
            .ToList();
    }

    public SkillDetailDto GetSkillContent(string name)
    {
        var meta = GetSkillMetadata(name);
        if (meta is not null &&
            (File.Exists(meta.FilePath) || string.Equals(meta.Location, "builtin", StringComparison.OrdinalIgnoreCase)))
        {
            return new SkillDetailDto(
                meta.Name,
                meta.Description,
                meta.Body,
                meta.FilePath,
                meta.Location,
                meta.DisableModelInvocation,
                meta.Context,
                meta.Model,
                meta.AllowedTools,
                meta.HooksJson);
        }

        var skillFile = ResolveSkillFile(name);
        if (!File.Exists(skillFile))
        {
            throw new FileNotFoundException($"Skill '{name}' not found.", skillFile);
        }

        var raw = File.ReadAllText(skillFile, Encoding.UTF8);
        var parsed = ParseSkillDocument(raw, name, skillFile, Path.GetDirectoryName(skillFile)!, "user");
        return new SkillDetailDto(
            parsed.Name,
            parsed.Description,
            parsed.Body,
            parsed.FilePath,
            parsed.Location,
            parsed.DisableModelInvocation,
            parsed.Context,
            parsed.Model,
            parsed.AllowedTools,
            parsed.HooksJson);
    }

    public SkillDetailDto SaveSkill(SkillSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Skill name is required.", nameof(request));
        }

        var slug = SanitizeFolderName(request.Name);
        var dir = Path.Combine(_skillsRoot, slug);
        Directory.CreateDirectory(dir);

        var skillFile = Path.Combine(dir, "SKILL.md");
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"name: {request.Name.Trim()}");
        sb.AppendLine($"description: {request.Description.Trim()}");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(request.Body ?? string.Empty);

        File.WriteAllText(skillFile, sb.ToString(), new UTF8Encoding(false));

        lock (_sync)
        {
            _cacheDirty = true;
        }

        var saved = ParseSkillDocument(sb.ToString(), request.Name.Trim(), skillFile, dir, "user");
        return new SkillDetailDto(
            saved.Name,
            saved.Description,
            saved.Body,
            saved.FilePath,
            saved.Location,
            saved.DisableModelInvocation,
            saved.Context,
            saved.Model,
            saved.AllowedTools,
            saved.HooksJson);
    }

    public bool DeleteSkill(string name)
    {
        var slug = SanitizeFolderName(name);
        var dir = Path.Combine(_skillsRoot, slug);
        if (!Directory.Exists(dir))
        {
            return false;
        }

        Directory.Delete(dir, recursive: true);

        lock (_sync)
        {
            _cacheDirty = true;
        }

        return true;
    }

    public string BuildSystemPromptSummary(IReadOnlyList<string>? filterNames = null)
    {
        var skills = ListSkillMetadata()
            .Where(s => !s.DisableModelInvocation)
            .ToList();

        if (filterNames is { Count: > 0 })
        {
            var set = new HashSet<string>(filterNames, StringComparer.OrdinalIgnoreCase);
            skills = skills.Where(s => set.Contains(s.Name)).ToList();
        }

        if (skills.Count == 0)
        {
            return string.Empty;
        }

        skills = skills
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Available local skills (call load_skill(name) to load instructions and bundled assets):");
        foreach (var s in skills)
        {
            sb.AppendLine($"- {s.Name}: {s.Description}");
        }
        return sb.ToString().TrimEnd();
    }

    public SkillLoadResult LoadSkillAsset(
        string name,
        string? assetPath = null,
        string? copyTemplateTo = null,
        ExtensionVariableContext? varCtx = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Skill name is required.", nameof(name));
        }

        var meta = GetSkillMetadata(name)
            ?? throw new FileNotFoundException($"Skill '{name}' not found.", ResolveSkillFile(name));

        var isVirtualBuiltIn = string.IsNullOrWhiteSpace(meta.SkillDir) &&
            string.Equals(meta.Location, "builtin", StringComparison.OrdinalIgnoreCase);

        var effectiveCtx = varCtx is null
            ? new ExtensionVariableContext(meta.SkillDir, PluginRoot: meta.SkillDir)
            : varCtx with
            {
                SkillDir = meta.SkillDir,
                PluginRoot = string.IsNullOrWhiteSpace(varCtx.PluginRoot) ? meta.SkillDir : varCtx.PluginRoot
            };

        if (isVirtualBuiltIn)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                if (!string.IsNullOrWhiteSpace(copyTemplateTo))
                {
                    throw new ArgumentException("assetPath is required when copyTemplateTo is specified.", nameof(copyTemplateTo));
                }

                var resolvedBuiltInBody = ExtensionVariableResolver.ResolveForLlm(meta.Body, effectiveCtx);
                return new SkillLoadResult(
                    meta.Name,
                    meta.Description,
                    resolvedBuiltInBody,
                    string.Empty,
                    meta.Context,
                    meta.AllowedTools,
                    meta.Model,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    Array.Empty<string>());
            }

            throw new FileNotFoundException($"Built-in skill '{meta.Name}' does not bundle external asset '{assetPath}'.", assetPath);
        }

        var references = EnumerateSafeAssets(meta.SkillDir, "references");
        var templates = EnumerateSafeAssets(meta.SkillDir, "templates");
        var scripts = EnumerateSafeAssets(meta.SkillDir, "scripts");

        // Mode 1: Load SKILL.md body + safe asset tree
        if (string.IsNullOrWhiteSpace(assetPath))
        {
            if (!string.IsNullOrWhiteSpace(copyTemplateTo))
            {
                throw new ArgumentException("assetPath is required when copyTemplateTo is specified.", nameof(copyTemplateTo));
            }

            var resolvedBody = ExtensionVariableResolver.ResolveForLlm(meta.Body, effectiveCtx);
            return new SkillLoadResult(
                meta.Name,
                meta.Description,
                resolvedBody,
                meta.SkillDir,
                meta.Context,
                meta.AllowedTools,
                meta.Model,
                references,
                templates,
                scripts);
        }

        // Validate assetPath against traversal, non-whitelisted roots, and symlink/junction escapes
        var resolvedAssetPath = SkillAssetPathGuard.ValidateAndResolveAssetPath(meta.SkillDir, assetPath);
        if (!File.Exists(resolvedAssetPath))
        {
            throw new FileNotFoundException($"Skill asset '{assetPath}' not found in skill '{meta.Name}'.", resolvedAssetPath);
        }

        var normalizedAsset = assetPath.Trim().Replace('\\', '/');
        var topDir = normalizedAsset.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];

        // Mode 3: Copy template losslessly to workspace
        if (!string.IsNullOrWhiteSpace(copyTemplateTo))
        {
            if (!string.Equals(topDir, "templates", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("copyTemplateTo is only supported for assets under 'templates/'.", nameof(assetPath));
            }

            if (string.IsNullOrWhiteSpace(effectiveCtx.WorkspaceDir))
            {
                throw new InvalidOperationException("Workspace directory is required in ExtensionVariableContext to copy a template.");
            }

            var destinationPath = SkillAssetPathGuard.ValidateWorkspaceTargetPath(effectiveCtx.WorkspaceDir, copyTemplateTo);
            var destParent = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destParent))
            {
                Directory.CreateDirectory(destParent);
            }

            File.Copy(resolvedAssetPath, destinationPath, overwrite: true);
            var fileLen = new FileInfo(destinationPath).Length;

            return new SkillLoadResult(
                meta.Name,
                meta.Description,
                $"Copied template '{normalizedAsset}' ({fileLen} bytes) to '{destinationPath}'.",
                meta.SkillDir,
                meta.Context,
                meta.AllowedTools,
                meta.Model,
                references,
                templates,
                scripts,
                CopiedToPath: destinationPath,
                CopiedBytes: fileLen);
        }

        // Mode 2: Read text reference/script asset with LLM variable resolution & 12k char cap
        if (string.Equals(topDir, "templates", StringComparison.OrdinalIgnoreCase) &&
            BinaryTemplateExtensions.Contains(Path.GetExtension(resolvedAssetPath)))
        {
            throw new InvalidOperationException(
                $"Binary template '{normalizedAsset}' cannot be read directly into LLM context; pass copyTemplateTo to copy it to the workspace.");
        }

        var bytes = File.ReadAllBytes(resolvedAssetPath);
        var decoded = DecodeText(bytes);
        var resolvedText = ExtensionVariableResolver.ResolveForLlm(decoded, effectiveCtx);

        if (resolvedText.Length > MaxReferenceOutputChars)
        {
            var omitted = resolvedText.Length - MaxReferenceOutputChars;
            resolvedText = string.Concat(
                resolvedText.AsSpan(0, MaxReferenceOutputChars),
                $"\n\n[Truncated {omitted} chars from '{normalizedAsset}' at {MaxReferenceOutputChars} char limit]");
        }

        return new SkillLoadResult(
            meta.Name,
            meta.Description,
            resolvedText,
            meta.SkillDir,
            meta.Context,
            meta.AllowedTools,
            meta.Model,
            references,
            templates,
            scripts);
    }

    public void Dispose()
    {
        FileSystemWatcher? userWatcher;
        FileSystemWatcher? workspaceWatcher;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hotReloadEnabled = false;
            userWatcher = DetachWatcher(ref _userWatcher);
            workspaceWatcher = DetachWatcher(ref _workspaceWatcher);
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        ReleaseWatcher(userWatcher);
        ReleaseWatcher(workspaceWatcher);
    }

    internal static (string Name, string Description, string Body) ParseSkillMarkdown(string raw, string fallbackName)
    {
        var doc = ParseSkillDocument(raw, fallbackName, string.Empty, string.Empty, "user");
        return (doc.Name, doc.Description, doc.Body);
    }

    internal static SkillMetadata ParseSkillDocument(
        string raw,
        string fallbackName,
        string filePath,
        string skillDir,
        string location)
    {
        var normalized = (raw ?? string.Empty).TrimStart('\uFEFF').Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new SkillMetadata(
                fallbackName,
                string.Empty,
                filePath,
                skillDir,
                location,
                [],
                "inline",
                null,
                false,
                null,
                null,
                normalized.Trim());
        }

        var lines = normalized.Split('\n');
        var endLineIdx = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            var trimmedLine = lines[i].Trim();
            if (trimmedLine is "---" or "...")
            {
                endLineIdx = i;
                break;
            }
        }

        if (endLineIdx < 0)
        {
            return new SkillMetadata(
                fallbackName,
                string.Empty,
                filePath,
                skillDir,
                location,
                [],
                "inline",
                null,
                false,
                null,
                null,
                normalized.Trim());
        }

        var frontmatterLines = lines[1..endLineIdx];
        var body = endLineIdx + 1 < lines.Length
            ? string.Join('\n', lines[(endLineIdx + 1)..]).TrimStart('\n')
            : string.Empty;

        var idx = 0;
        var map = ParseYamlMapping(frontmatterLines, ref idx, 0);

        var name = GetString(map, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = fallbackName;
        }

        var description = GetString(map, "description") ?? string.Empty;
        var allowedTools = GetStringList(map, "allowed-tools");
        var contextRaw = GetString(map, "context");
        var context = string.Equals(contextRaw?.Trim(), "fork", StringComparison.OrdinalIgnoreCase)
            ? "fork"
            : "inline";
        var model = GetString(map, "model");
        if (string.IsNullOrWhiteSpace(model))
        {
            model = null;
        }

        var disableModelInvocation = GetBool(map, "disable-model-invocation");

        IReadOnlyDictionary<string, object?>? hooks = null;
        string? hooksJson = null;
        if (TryGetIgnoreCase(map, "hooks", out var hooksObj) && hooksObj is Dictionary<string, object?> hooksDict)
        {
            hooks = hooksDict;
            hooksJson = JsonSerializer.Serialize(hooksDict, RpcJsonOptions.Default);
        }

        return new SkillMetadata(
            name.Trim(),
            description.Trim(),
            filePath,
            skillDir,
            location,
            allowedTools,
            context,
            model?.Trim(),
            disableModelInvocation,
            hooks,
            hooksJson,
            body);
    }

    private IReadOnlyList<SkillMetadata> LoadAllSkillsLocked()
    {
        var byName = new Dictionary<string, SkillMetadata>(StringComparer.OrdinalIgnoreCase);

        LoadRootIntoDictionary(_skillsRoot, "user", byName);
        if (!string.IsNullOrWhiteSpace(_workspaceSkillsRoot))
        {
            LoadRootIntoDictionary(_workspaceSkillsRoot, "workspace", byName);
        }

        return byName.Values
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static void LoadRootIntoDictionary(
        string rootDir,
        string location,
        Dictionary<string, SkillMetadata> byName)
    {
        if (!Directory.Exists(rootDir))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(rootDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var skillFile = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(skillFile))
            {
                continue;
            }

            var folderName = Path.GetFileName(dir);
            var raw = DecodeText(File.ReadAllBytes(skillFile));
            var parsed = ParseSkillDocument(raw, folderName, skillFile, dir, location);
            byName[parsed.Name] = parsed;
        }
    }

    private static IReadOnlyList<string> EnumerateSafeAssets(string skillDir, string subFolder)
    {
        var folderPath = Path.Combine(skillDir, subFolder);
        if (!Directory.Exists(folderPath))
        {
            return [];
        }

        try
        {
            // Ensure the top-level subfolder itself is not a symlink escaping skillDir
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, subFolder);
        }
        catch
        {
            return [];
        }

        var results = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(skillDir, file).Replace('\\', '/');
            if (SkillAssetPathGuard.IsSafeAssetFile(skillDir, rel))
            {
                results.Add(rel);
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private string ResolveSkillFile(string name)
    {
        var slug = SanitizeFolderName(name);
        if (!string.IsNullOrWhiteSpace(_workspaceSkillsRoot))
        {
            var wsDirect = Path.Combine(_workspaceSkillsRoot, slug, "SKILL.md");
            if (File.Exists(wsDirect))
            {
                return wsDirect;
            }
        }

        var direct = Path.Combine(_skillsRoot, slug, "SKILL.md");
        if (File.Exists(direct))
        {
            return direct;
        }

        foreach (var root in new[] { _workspaceSkillsRoot, _skillsRoot })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var candidate = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var (parsedName, _, _) = ParseSkillMarkdown(File.ReadAllText(candidate, Encoding.UTF8), Path.GetFileName(dir));
                if (string.Equals(parsedName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return direct;
    }

    private FileSystemWatcher? CreateWatcherIfExists(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return null;
        }

        var watcher = new FileSystemWatcher(dir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            EnableRaisingEvents = false
        };

        watcher.Changed += OnWatcherEvent;
        watcher.Created += OnWatcherEvent;
        watcher.Deleted += OnWatcherEvent;
        watcher.Renamed += OnWatcherRenamed;
        watcher.Error += OnWatcherError;
        return watcher;
    }

    private static void StartWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
        }
    }

    internal bool IsHotReloadDegraded
    {
        get
        {
            lock (_sync)
            {
                return _hotReloadDegraded;
            }
        }
    }

    internal bool IsHotReloadRaisingEvents
    {
        get
        {
            FileSystemWatcher? userWatcher;
            FileSystemWatcher? workspaceWatcher;
            lock (_sync)
            {
                userWatcher = _userWatcher;
                workspaceWatcher = _workspaceWatcher;
            }

            return IsRaising(userWatcher) || IsRaising(workspaceWatcher);
        }
    }

    private static bool IsRaising(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return false;
        }

        try
        {
            return watcher.EnableRaisingEvents;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal void SimulateWatcherError()
    {
        object sender;
        lock (_sync)
        {
            sender = (object?)_userWatcher ?? (object?)_workspaceWatcher ?? this;
        }

        OnWatcherError(sender, new ErrorEventArgs(new IOException("simulated skill watcher error")));
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        ScheduleReload();
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        ScheduleReload();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _ = e;
        try
        {
            var failing = sender as FileSystemWatcher;
            lock (_sync)
            {
                if (_disposed)
                {
                    failing = null;
                }
                else
                {
                    _hotReloadDegraded = true;
                    _cacheDirty = true;
                }
            }

            if (failing is null)
            {
                return;
            }

            try
            {
                failing.EnableRaisingEvents = false;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private void ScheduleReload()
    {
        lock (_sync)
        {
            if (_disposed || !_hotReloadEnabled)
            {
                return;
            }

            _cacheDirty = true;
            _debounceTimer?.Change(HotReloadDebounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        Action? handler;
        lock (_sync)
        {
            if (_disposed || !_hotReloadEnabled)
            {
                return;
            }

            _cachedSkills = LoadAllSkillsLocked();
            _cacheDirty = false;
            handler = SkillsReloaded;
        }

        handler?.Invoke();
    }

    private FileSystemWatcher? DetachWatcher(ref FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return null;
        }

        var detached = watcher;
        detached.Changed -= OnWatcherEvent;
        detached.Created -= OnWatcherEvent;
        detached.Deleted -= OnWatcherEvent;
        detached.Renamed -= OnWatcherRenamed;
        detached.Error -= OnWatcherError;
        watcher = null;
        return detached;
    }

    private static void ReleaseWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
        }

        watcher.Dispose();
    }

    private static string ResolveWorkspaceSkillsDir(string workspaceRoot)
        => Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny", "skills");

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(936).GetString(bytes);
        }
    }

    #region Dependency-Free YAML Frontmatter Parser

    private static Dictionary<string, object?> ParseYamlMapping(string[] lines, ref int index, int minIndent)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        while (index < lines.Length)
        {
            if (IsSkippableLine(lines[index]))
            {
                index++;
                continue;
            }

            var indent = CountLeadingSpaces(lines[index]);
            if (indent < minIndent)
            {
                break;
            }

            var trimmed = lines[index].TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                break;
            }

            var colonIdx = FindMappingColonIndex(trimmed);
            if (colonIdx <= 0)
            {
                index++;
                continue;
            }

            var key = UnquoteScalar(trimmed[..colonIdx].Trim());
            var rest = trimmed[(colonIdx + 1)..].Trim();
            index++;

            if (IsBlockScalarHeader(rest, out var isFolded, out var chomp))
            {
                result[key] = ParseBlockScalar(lines, ref index, indent, isFolded, chomp);
                continue;
            }

            var restWithoutComment = StripInlineComment(rest);
            if (string.IsNullOrEmpty(restWithoutComment))
            {
                var nextIdx = PeekNextSignificantLine(lines, index);
                if (nextIdx >= 0)
                {
                    var nextIndent = CountLeadingSpaces(lines[nextIdx]);
                    var nextTrimmed = lines[nextIdx].TrimStart();
                    if ((nextTrimmed.StartsWith("- ", StringComparison.Ordinal) || nextTrimmed == "-") && nextIndent >= indent)
                    {
                        index = nextIdx;
                        result[key] = ParseYamlSequence(lines, ref index, nextIndent);
                        continue;
                    }

                    if (nextIndent > indent)
                    {
                        index = nextIdx;
                        result[key] = ParseYamlMapping(lines, ref index, nextIndent);
                        continue;
                    }
                }

                result[key] = string.Empty;
                continue;
            }

            if (restWithoutComment.StartsWith('[') && restWithoutComment.EndsWith(']'))
            {
                result[key] = ParseInlineList(restWithoutComment);
                continue;
            }

            result[key] = ParseScalarValue(restWithoutComment);
        }

        return result;
    }

    private static List<object?> ParseYamlSequence(string[] lines, ref int index, int itemIndent)
    {
        var list = new List<object?>();

        while (index < lines.Length)
        {
            if (IsSkippableLine(lines[index]))
            {
                index++;
                continue;
            }

            var indent = CountLeadingSpaces(lines[index]);
            if (indent < itemIndent)
            {
                break;
            }

            var trimmed = lines[index].TrimStart();
            if (!trimmed.StartsWith('-'))
            {
                break;
            }

            if (trimmed.Length > 1 && trimmed[1] != ' ' && trimmed[1] != '\t')
            {
                break;
            }

            var afterDash = trimmed.Length > 1 ? trimmed[1..].TrimStart() : string.Empty;
            index++;

            var afterDashClean = StripInlineComment(afterDash);
            if (string.IsNullOrEmpty(afterDashClean))
            {
                var nextIdx = PeekNextSignificantLine(lines, index);
                if (nextIdx >= 0 && CountLeadingSpaces(lines[nextIdx]) > indent)
                {
                    var nextTrimmed = lines[nextIdx].TrimStart();
                    var nextIndent = CountLeadingSpaces(lines[nextIdx]);
                    index = nextIdx;
                    list.Add(nextTrimmed.StartsWith("- ", StringComparison.Ordinal) || nextTrimmed == "-"
                        ? ParseYamlSequence(lines, ref index, nextIndent)
                        : ParseYamlMapping(lines, ref index, nextIndent));
                }
                else
                {
                    list.Add(string.Empty);
                }

                continue;
            }

            var inlineColon = FindMappingColonIndex(afterDash);
            if (inlineColon > 0)
            {
                var itemMap = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var firstKey = UnquoteScalar(afterDash[..inlineColon].Trim());
                var firstRest = afterDash[(inlineColon + 1)..].Trim();
                var firstRestClean = StripInlineComment(firstRest);

                if (IsBlockScalarHeader(firstRest, out var isFolded, out var chomp))
                {
                    itemMap[firstKey] = ParseBlockScalar(lines, ref index, indent + 2, isFolded, chomp);
                }
                else if (string.IsNullOrEmpty(firstRestClean))
                {
                    var nextIdx = PeekNextSignificantLine(lines, index);
                    if (nextIdx >= 0 && CountLeadingSpaces(lines[nextIdx]) > indent + 2)
                    {
                        var nextIndent = CountLeadingSpaces(lines[nextIdx]);
                        var nextTrimmed = lines[nextIdx].TrimStart();
                        index = nextIdx;
                        itemMap[firstKey] = nextTrimmed.StartsWith("- ", StringComparison.Ordinal) || nextTrimmed == "-"
                            ? ParseYamlSequence(lines, ref index, nextIndent)
                            : ParseYamlMapping(lines, ref index, nextIndent);
                    }
                    else
                    {
                        itemMap[firstKey] = string.Empty;
                    }
                }
                else if (firstRestClean.StartsWith('[') && firstRestClean.EndsWith(']'))
                {
                    itemMap[firstKey] = ParseInlineList(firstRestClean);
                }
                else
                {
                    itemMap[firstKey] = ParseScalarValue(firstRestClean);
                }

                var nestedMap = ParseYamlMapping(lines, ref index, indent + 1);
                foreach (var (k, v) in nestedMap)
                {
                    itemMap[k] = v;
                }

                list.Add(itemMap);
                continue;
            }

            if (afterDashClean.StartsWith('[') && afterDashClean.EndsWith(']'))
            {
                list.Add(ParseInlineList(afterDashClean));
                continue;
            }

            list.Add(ParseScalarValue(afterDashClean));
        }

        return list;
    }

    private static string ParseBlockScalar(string[] lines, ref int index, int parentIndent, bool isFolded, char chomp)
    {
        var collected = new List<(int Indent, string Content)>();
        var blockIndent = -1;

        while (index < lines.Length)
        {
            var rawLine = lines[index];
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                collected.Add((0, string.Empty));
                index++;
                continue;
            }

            var lineIndent = CountLeadingSpaces(rawLine);
            if (lineIndent <= parentIndent)
            {
                break;
            }

            if (blockIndent < 0)
            {
                blockIndent = lineIndent;
            }

            var sliceStart = Math.Min(blockIndent, rawLine.Length);
            collected.Add((lineIndent, rawLine[sliceStart..]));
            index++;
        }

        // Trim trailing empty lines unless '+' chomping
        if (chomp != '+')
        {
            while (collected.Count > 0 && string.IsNullOrEmpty(collected[^1].Content))
            {
                collected.RemoveAt(collected.Count - 1);
            }
        }

        if (collected.Count == 0)
        {
            return string.Empty;
        }

        if (!isFolded)
        {
            return string.Join('\n', collected.Select(c => c.Content)).TrimEnd('\n');
        }

        var sb = new StringBuilder();
        for (var i = 0; i < collected.Count; i++)
        {
            var line = collected[i].Content;
            if (string.IsNullOrEmpty(line))
            {
                sb.Append('\n');
                continue;
            }

            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append(' ');
            }

            sb.Append(line.TrimEnd());
        }

        return sb.ToString().Trim();
    }

    private static List<object?> ParseInlineList(string raw)
    {
        var inner = raw[1..^1].Trim();
        var items = new List<object?>();
        if (string.IsNullOrEmpty(inner))
        {
            return items;
        }

        var sb = new StringBuilder();
        char quote = '\0';
        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"' && i + 1 < inner.Length)
                {
                    sb.Append(ch);
                    sb.Append(inner[++i]);
                    continue;
                }

                if (ch == quote)
                {
                    quote = '\0';
                }

                sb.Append(ch);
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                sb.Append(ch);
                continue;
            }

            if (ch == ',')
            {
                var token = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(token))
                {
                    items.Add(ParseScalarValue(token));
                }
                sb.Clear();
                continue;
            }

            sb.Append(ch);
        }

        var last = sb.ToString().Trim();
        if (!string.IsNullOrEmpty(last))
        {
            items.Add(ParseScalarValue(last));
        }

        return items;
    }

    private static object? ParseScalarValue(string raw)
    {
        if ((raw.StartsWith('"') && raw.EndsWith('"') && raw.Length >= 2) ||
            (raw.StartsWith('\'') && raw.EndsWith('\'') && raw.Length >= 2))
        {
            return UnquoteScalar(raw);
        }

        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase) || raw == "~")
        {
            return null;
        }

        return raw;
    }

    private static string UnquoteScalar(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var inner = raw[1..^1];
            return inner
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\r", "\r", StringComparison.Ordinal)
                .Replace("\\t", "\t", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }

    private static bool IsBlockScalarHeader(string rest, out bool isFolded, out char chomp)
    {
        isFolded = false;
        chomp = '\0';
        var clean = StripInlineComment(rest);
        if (string.IsNullOrEmpty(clean))
        {
            return false;
        }

        if (clean[0] is '|' or '>')
        {
            isFolded = clean[0] == '>';
            for (var i = 1; i < clean.Length; i++)
            {
                if (clean[i] is '-' or '+')
                {
                    chomp = clean[i];
                }
                else if (!char.IsDigit(clean[i]))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private static int FindMappingColonIndex(string line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"')
                {
                    i++;
                }
                else if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t'))
            {
                return i;
            }
        }

        return -1;
    }

    private static string StripInlineComment(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        char quote = '\0';
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"')
                {
                    i++;
                }
                else if (ch == quote)
                {
                    quote = '\0';
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == '#' && (i == 0 || char.IsWhiteSpace(value[i - 1])))
            {
                return value[..i].TrimEnd();
            }
        }

        return value.Trim();
    }

    private static bool IsSkippableLine(string line)
    {
        var trimmed = line.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#');
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }
        return count;
    }

    private static int PeekNextSignificantLine(string[] lines, int startIndex)
    {
        for (var i = startIndex; i < lines.Length; i++)
        {
            if (!IsSkippableLine(lines[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool TryGetIgnoreCase(Dictionary<string, object?> map, string key, out object? value)
        => map.TryGetValue(key, out value);

    private static string? GetString(Dictionary<string, object?> map, string key)
    {
        if (!TryGetIgnoreCase(map, key, out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            _ => raw.ToString()
        };
    }

    private static bool GetBool(Dictionary<string, object?> map, string key)
    {
        if (!TryGetIgnoreCase(map, key, out var raw) || raw is null)
        {
            return false;
        }

        if (raw is bool b)
        {
            return b;
        }

        if (raw is string s)
        {
            return string.Equals(s.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static IReadOnlyList<string> GetStringList(Dictionary<string, object?> map, string key)
    {
        if (!TryGetIgnoreCase(map, key, out var raw) || raw is null)
        {
            return [];
        }

        if (raw is List<object?> items)
        {
            return items
                .Select(x => x?.ToString()?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (raw is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return [];
    }

    #endregion

    private static string SanitizeFolderName(string name)
    {
        var cleaned = InvalidSlugChars().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "skill" : cleaned;
    }

    [GeneratedRegex(@"[^a-z0-9\-_]+", RegexOptions.Compiled)]
    private static partial Regex InvalidSlugChars();
}
