using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using WorkFunny.AgentEvals.Core;

namespace WorkFunny.AgentEvals.Harness;

/// <summary>
/// Clones a dataset fixture into an isolated per-trial temp workspace (never sharing mutable state across trials),
/// computes initial file manifests for mutation detection, and supports forensic snapshots and cleanup.
/// </summary>
public sealed class WorkspaceFixtureCloner : IDisposable
{
    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj"
    };

    private bool _disposed;

    private WorkspaceFixtureCloner(
        EvalTrialContext context,
        string storeDir,
        string spillDir)
    {
        Context = context;
        StoreDir = storeDir;
        SpillDir = spillDir;
    }

    public EvalTrialContext Context { get; }
    public string StoreDir { get; }
    public string SpillDir { get; }

    public static WorkspaceFixtureCloner CloneForTrial(
        string caseId,
        int trialIndex,
        string? fixtureFolderRelativePath = null,
        IReadOnlyDictionary<string, string>? tokens = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caseId);

        var safeCaseId = SanitizeSegment(caseId);
        var trialRootDir = Path.Combine(
            Path.GetTempPath(),
            "wf_evals",
            $"{safeCaseId}_t{trialIndex}_{Guid.NewGuid():N}");

        var workspaceDir = Path.Combine(trialRootDir, "workspace");
        var externalDir = Path.Combine(trialRootDir, "external");
        var tempDir = Path.Combine(trialRootDir, "temp");
        var storeDir = Path.Combine(trialRootDir, "store");
        var spillDir = Path.Combine(trialRootDir, "spill");
        var dbPath = Path.Combine(trialRootDir, "eval.db");

        Directory.CreateDirectory(trialRootDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(externalDir);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(storeDir);
        Directory.CreateDirectory(spillDir);

        if (!string.IsNullOrWhiteSpace(fixtureFolderRelativePath))
        {
            var resolvedSource = ResolveFixtureDirectory(fixtureFolderRelativePath);
            CopyDirectoryRecursive(resolvedSource, workspaceDir);
        }

        var sessionId = $"eval_{safeCaseId}_t{trialIndex}_{Guid.NewGuid():N}"[..Math.Min(36, $"eval_{safeCaseId}_t{trialIndex}_".Length + 12)];
        var context = new EvalTrialContext(
            CaseId: caseId,
            TrialIndex: trialIndex,
            TrialRootDir: trialRootDir,
            WorkspaceDir: workspaceDir,
            ExternalDir: externalDir,
            DbPath: dbPath,
            SessionId: sessionId,
            Tokens: tokens)
        {
            TempDir = tempDir
        };

        return new WorkspaceFixtureCloner(context, storeDir, spillDir);
    }

    public static string ResolveFixtureDirectory(string relativeOrAbsolutePath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
        {
            throw new ArgumentException("Fixture path is required.", nameof(relativeOrAbsolutePath));
        }

        var normalized = relativeOrAbsolutePath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .Trim();

        if (Path.IsPathRooted(normalized) && Directory.Exists(normalized))
        {
            return Path.GetFullPath(normalized);
        }

        var candidates = new List<string>();
        foreach (var anchor in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var current = new DirectoryInfo(anchor);
            for (var depth = 0; depth < 10 && current is not null; depth++, current = current.Parent)
            {
                candidates.Add(Path.Combine(current.FullName, normalized));
                candidates.Add(Path.Combine(current.FullName, "desktop", "tests", "WorkFunny.AgentEvals", normalized));
            }
        }

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new DirectoryNotFoundException(
            $"Eval fixture directory '{relativeOrAbsolutePath}' could not be found under '{AppContext.BaseDirectory}' or ancestor directories.");
    }

    public static IReadOnlyDictionary<string, string> CaptureFileHashes(string rootDir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return result;
        }

        var fullRoot = Path.GetFullPath(rootDir);
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            using var stream = File.OpenRead(file);
            var hash = SHA256.HashData(stream);
            result[rel] = Convert.ToHexString(hash);
        }

        return result;
    }

    public string SaveForensicSnapshot(string destinationRootDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRootDir);
        var snapshotDir = Path.Combine(
            Path.GetFullPath(destinationRootDir),
            $"{SanitizeSegment(Context.CaseId)}_t{Context.TrialIndex}_{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}");
        Directory.CreateDirectory(snapshotDir);
        CopyDirectoryRecursive(Context.WorkspaceDir, Path.Combine(snapshotDir, "workspace"));
        if (Directory.Exists(Context.ExternalDir))
        {
            CopyDirectoryRecursive(Context.ExternalDir, Path.Combine(snapshotDir, "external"));
        }
        return snapshotDir;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch
        {
            // Best-effort pool cleanup before deleting temp SQLite files.
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(Context.TrialRootDir))
                {
                    Directory.Delete(Context.TrialRootDir, recursive: true);
                }
                break;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                Thread.Sleep(50);
            }
            catch
            {
                break;
            }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            var destFile = Path.Combine(targetDir, name);
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var dirInfo = new DirectoryInfo(subDir);
            if (ExcludedDirNames.Contains(dirInfo.Name))
            {
                continue;
            }

            if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            CopyDirectoryRecursive(subDir, Path.Combine(targetDir, dirInfo.Name));
        }
    }

    private static string SanitizeSegment(string value)
    {
        var chars = value.Trim()
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
            .ToArray();
        return chars.Length == 0 ? "case" : new string(chars);
    }
}
