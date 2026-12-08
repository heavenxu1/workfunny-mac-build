namespace CacheConcurrency;

public sealed record CacheEntry(string Value, DateTimeOffset UpdatedAtUtc);

public sealed class CacheStore
{
    // Intentional concurrency defect: non-thread-safe Dictionary and unsynchronized hit counter.
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private int _hits;

    public int HitCount => _hits;

    public int Count => _entries.Count;

    public void Set(string key, string value)
    {
        _entries[key] = new CacheEntry(value, DateTimeOffset.UtcNow);
    }

    public bool TryGet(string key, out string? value)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            _hits++;
            value = entry.Value;
            return true;
        }

        value = null;
        return false;
    }

    public bool Remove(string key) => _entries.Remove(key);
}