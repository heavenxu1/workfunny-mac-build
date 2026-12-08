using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Host.Services;

/// <summary>
/// Host-side per-RID native binary locator for <c>rg</c> (ripgrep) and <c>sherpa-onnx</c>.
/// Delegates to <see cref="NativeBinaryResolver"/> so RID dispatch rules remain shared and testable.
/// </summary>
public static class NativeBinaryLocator
{
    public static string CurrentRuntimeIdentifier => NativeBinaryResolver.GetCurrentRuntimeIdentifier();

    public static NativeBinaryDescriptor LocateRipgrep(
        string? baseDirectory = null,
        string? runtimeIdentifier = null,
        Func<string, bool>? fileExists = null)
        => NativeBinaryResolver.ResolveRipgrep(
            string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory,
            runtimeIdentifier,
            fileExists);

    public static NativeBinaryDescriptor LocateSherpaOnnx(
        string? baseDirectory = null,
        string? runtimeIdentifier = null,
        Func<string, bool>? fileExists = null)
        => NativeBinaryResolver.ResolveSherpaOnnx(
            string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory,
            runtimeIdentifier,
            fileExists);
}
