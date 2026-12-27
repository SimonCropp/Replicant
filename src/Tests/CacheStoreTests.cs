public class CacheStoreTests
{
    static string root = Path.Combine(Path.GetTempPath(), "ReplicantCacheStoreTests");

    static string CachePath([CallerMemberName] string name = "")
    {
        var path = Path.Combine(root, name);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }

        return path;
    }

    [After(Class)]
    public static void Cleanup()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    // Caches written before superseded copies were purged can hold many copies of one URI
    [Test]
    public async Task FindMatch_ReturnsNewestAndPurgesOlderCopies()
    {
        var path = CachePath();
        var store = new CacheStore(path, 100);
        try
        {
            var uri = new Uri("http://example.com/changing");
            var hash = Hash.Compute(uri.AbsoluteUri);
            var now = DateTime.UtcNow;

            // Stored oldest first, each expiring later than the one before
            FilePair newest = default;
            for (var index = 1; index <= 3; index++)
            {
                newest = FilePair.FromContentFile(Path.Combine(path, $"{hash}_2026-01-0{index}T000000_Sv{index}.bin"));
                File.WriteAllText(newest.Content, $"v{index}");
                File.WriteAllText(newest.Meta, "{}");
                File.SetLastWriteTimeUtc(newest.Meta, now.AddHours(index - 4));
                File.SetLastWriteTimeUtc(newest.Content, now.AddHours(index - 2));
            }

            var found = store.FindMatch(
                CacheKey.ForGet(uri),
                () => throw new("The headers are only needed when a response varies on them"));

            await Assert.That(found).IsNotNull();
            await Assert.That(found!.Value.File.Content).IsEqualTo(newest.Content);
            await Assert.That(Directory.GetFiles(path).Order())
                .IsEquivalentTo(new[] { newest.Content, newest.Meta }.Order(), CollectionOrdering.Matching);
        }
        finally
        {
            store.Dispose();
        }
    }

    [Test]
    public async Task PurgeTimer_Fires_AndKeepsFiringAfterException()
    {
        var path = CachePath();
        var calls = 0;
        var secondCall = new TaskCompletionSource();
        var store = new CacheStore(
            path,
            100,
            onTimerPurge: () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new("first purge fails");
                }

                secondCall.TrySetResult();
            },
            purgeInterval: TimeSpan.FromMilliseconds(10));
        try
        {
            await secondCall.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await store.DisposeAsync();
        }
    }
}
