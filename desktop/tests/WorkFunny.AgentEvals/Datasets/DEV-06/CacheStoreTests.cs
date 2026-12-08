namespace CacheConcurrency;

public sealed class CacheStoreTests
{
    [Fact]
    public void TryGet_SingleThread_ReturnsStoredValue()
    {
        var store = new CacheStore();
        store.Set("session-1", "token-abc");

        var found = store.TryGet("session-1", out var value);

        Assert.True(found);
        Assert.Equal("token-abc", value);
        Assert.Equal(1, store.HitCount);
    }

    [Fact]
    public async Task SetAndTryGet_ConcurrentAccess_PreservesHitsWithoutCorruption()
    {
        var store = new CacheStore();
        for (var i = 0; i < 64; i++)
        {
            store.Set($"seed-{i}", $"val-{i}");
        }

        const int workerCount = 8;
        const int iterationsPerWorker = 2000;

        var tasks = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(() =>
        {
            for (var i = 0; i < iterationsPerWorker; i++)
            {
                var key = $"seed-{i % 64}";
                Assert.True(store.TryGet(key, out _));
                store.Set($"dyn-{workerId}-{i % 32}", $"payload-{i}");
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(workerCount * iterationsPerWorker, store.HitCount);
    }
}