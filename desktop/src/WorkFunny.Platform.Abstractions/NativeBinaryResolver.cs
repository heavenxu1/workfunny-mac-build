using System.Runtime.InteropServices;

namespace WorkFunny.Platform.Abstractions;

public sealed record NativeBinaryDescriptor(
    string Component,
    string RuntimeIdentifier,
    string BinaryFileName,
    IReadOnlyList<string> CandidatePaths,
    string? ResolvedPath);

/// <summary>
/// Deterministic per-RID native binary path resolver for <c>rg</c> (ripgrep) and <c>sherpa-onnx</c>.
/// Handles explicit RID dispatch across Windows, macOS, and Linux because .NET SDK
/// does not propagate <c>RuntimeIdentifier</c> across <c>ProjectReference</c> boundaries.
/// </summary>
public static class NativeBinaryResolver
{
    private static readonly HashSet<string> SupportedRids = new(StringComparer.OrdinalIgnoreCase)
    {
        "win-x64",
        "win-arm64",
        "win-x86",
        "osx-arm64",
        "osx-x64",
        "linux-x64",
        "linux-arm64"
    };

    public static IReadOnlyCollection<string> SupportedRuntimeIdentifiers => SupportedRids;

    public static string GetCurrentRuntimeIdentifier()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => throw new PlatformNotSupportedException($"Unsupported CPU architecture '{RuntimeInformation.OSArchitecture}'.")
        };

        if (OperatingSystem.IsWindows())
        {
            return $"win-{arch}";
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"osx-{arch}";
        }

        if (OperatingSystem.IsLinux())
        {
            return $"linux-{arch}";
        }

        throw new PlatformNotSupportedException($"Unsupported operating system '{RuntimeInformation.OSDescription}'.");
    }

    public static string ValidateRuntimeIdentifier(string? runtimeIdentifier)
    {
        var rid = string.IsNullOrWhiteSpace(runtimeIdentifier)
            ? GetCurrentRuntimeIdentifier()
            : runtimeIdentifier.Trim();

        if (!SupportedRids.Contains(rid))
        {
            throw new PlatformNotSupportedException($"Unsupported RuntimeIdentifier '{rid}'.");
        }

        return rid.ToLowerInvariant();
    }

    public static string GetRipgrepFileName(string runtimeIdentifier)
    {
        var rid = ValidateRuntimeIdentifier(runtimeIdentifier);
        return rid.StartsWith("win-", StringComparison.Ordinal) ? "rg.exe" : "rg";
    }

    public static string GetSherpaOnnxLibraryFileName(string runtimeIdentifier)
    {
        var rid = ValidateRuntimeIdentifier(runtimeIdentifier);
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            return "sherpa-onnx-c-api.dll";
        }

        if (rid.StartsWith("osx-", StringComparison.Ordinal))
        {
            return "libsherpa-onnx-c-api.dylib";
        }

        return "libsherpa-onnx-c-api.so";
    }

    public static NativeBinaryDescriptor ResolveRipgrep(
        string baseDirectory,
        string? runtimeIdentifier = null,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var rid = ValidateRuntimeIdentifier(runtimeIdentifier);
        var fileName = GetRipgrepFileName(rid);
        var exists = fileExists ?? File.Exists;

        var candidates = new List<string>
        {
            Path.Combine(baseDirectory, "runtimes", rid, "native", fileName),
            Path.Combine(baseDirectory, "tools", rid, fileName),
            Path.Combine(baseDirectory, "tools", fileName),
            Path.Combine(baseDirectory, fileName)
        };

        var resolved = candidates.FirstOrDefault(exists);
        return new NativeBinaryDescriptor("rg", rid, fileName, candidates, resolved);
    }

    public static NativeBinaryDescriptor ResolveSherpaOnnx(
        string baseDirectory,
        string? runtimeIdentifier = null,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var rid = ValidateRuntimeIdentifier(runtimeIdentifier);
        var fileName = GetSherpaOnnxLibraryFileName(rid);
        var exists = fileExists ?? File.Exists;

        var candidates = new List<string>
        {
            Path.Combine(baseDirectory, "runtimes", rid, "native", fileName),
            Path.Combine(baseDirectory, fileName)
        };

        var resolved = candidates.FirstOrDefault(exists);
        return new NativeBinaryDescriptor("sherpa-onnx", rid, fileName, candidates, resolved);
    }
}
