using System.Collections.Concurrent;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Thread-safe per-canonical-path mutual exclusion registry shared between
/// <see cref="EditorService"/> and <see cref="WorkspaceFileTools"/>.
/// </summary>
public sealed class FileMutationLockRegistry
{
    public static FileMutationLockRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IDisposable Acquire(string fullPath)
    {
        var key = NormalizeKey(fullPath);
        var sem = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        sem.Wait();
        return new Releaser(sem);
    }

    public async Task<IDisposable> AcquireAsync(string fullPath, CancellationToken ct = default)
    {
        var key = NormalizeKey(fullPath);
        var sem = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(sem);
    }

    private static string NormalizeKey(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("File path is required for lock acquisition.", nameof(fullPath));
        }

        return WorkFunny.Platform.Abstractions.PathKey.Normalize(fullPath);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private int _released;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _semaphore.Release();
            }
        }
    }
}
