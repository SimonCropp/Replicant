class CacheStore
{
    static ConcurrentDictionary<string, byte> activeDirectories = new(StringComparer.OrdinalIgnoreCase);

    string directory;
    int maxEntries;
    Timer timer;
    Action purgeOldAction;
    TimeSpan purgeInterval;

    static TimeSpan defaultPurgeInterval = TimeSpan.FromMinutes(10);
    static TimeSpan ignoreTimeSpan = TimeSpan.FromMilliseconds(-1);

    static JsonSerializerOptions serializerOptions = new()
    {
        WriteIndented = true
    };

    static JsonWriterOptions writerOptions = new()
    {
        Indented = true
    };

    public CacheStore(string directory, int maxEntries, Action? onTimerPurge = null, TimeSpan? purgeInterval = null)
    {
        Guard.AgainstNullOrEmpty(directory, nameof(directory));
        if (maxEntries < 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "maxEntries must be greater than 100");
        }

        this.directory = Path.GetFullPath(directory);

        if (!activeDirectories.TryAdd(this.directory, 0))
        {
            throw new($"A cache already exists for directory '{this.directory}'. Use a shared ReplicantCache instance instead of creating multiple caches for the same directory.");
        }

        this.maxEntries = maxEntries;

        Directory.CreateDirectory(this.directory);

        purgeOldAction = onTimerPurge ?? PurgeOld;
        this.purgeInterval = purgeInterval ?? defaultPurgeInterval;
        // One shot: the callback schedules the next purge once it finishes, so purges never overlap.
        timer = new(_ => PurgeOldAndReschedule(), null, this.purgeInterval, ignoreTimeSpan);
    }

    public FilePair? FindContentFile(CacheKey key)
    {
        var copies = GetCopies(key.KeyHash);

        if (copies.Count == 0)
        {
            return null;
        }

        var newest = copies.MaxBy(_ => _.stored);
        PurgeCopiesStoredBefore(copies, newest.stored);

        if (key.RejectsHeadResponse &&
            IsHeadResponse(newest.pair))
        {
            TryPurge(newest.pair);
            return null;
        }

        return newest.pair;
    }

    // HEAD and GET used to share a key, so an entry written then can hold a HEAD response where a GET finds it.
    // No content but a Content-Length above zero means it answered a HEAD. A HEAD response that had no
    // Content-Length looks the same as an empty GET response, so it is not detected.
    static bool IsHeadResponse(FilePair pair)
    {
        try
        {
            if (new FileInfo(pair.Content).Length != 0)
            {
                return false;
            }

            return MetaData.ReadMeta(pair.Meta)
                .ContentHeaders
                .Any(_ => _.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                          _.Value.Any(value => long.TryParse(value, out var length) && length > 0));
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not check item for a HEAD response. Path: {pair.Content}. Error: {exception.Message}");
            return false;
        }
    }

    // Each stored response gets a file name from its Last-Modified and ETag, so storing a newer
    // response for a key does not replace the older copy. Order the copies by when they were stored.
    List<(FilePair pair, DateTime stored)> GetCopies(string hash) =>
        Directory
            .EnumerateFiles(directory, $"{hash}_*.bin")
            .Select(FilePair.FromContentFile)
            .Select(_ => (_, _.GetStoredTime()))
            .ToList();

    static void PurgeCopiesStoredBefore(List<(FilePair pair, DateTime stored)> copies, DateTime stored)
    {
        foreach (var copy in copies)
        {
            if (copy.stored < stored)
            {
                TryPurge(copy.pair);
            }
        }
    }

    // A superseded copy that cannot be removed now is removed on a later lookup or store.
    // Failing to remove it must not fail the request that found or stored the newer copy.
    static void TryPurge(FilePair pair)
    {
        try
        {
            pair.PurgeItem();
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not purge superseded item. Path: {pair.Content}. Error: {exception.Message}");
        }
    }

    public async Task<FilePair> AddItemAsync(
        Cancel cancel,
        Func<Cancel, Task<Stream>> contentFunc,
        MetaData meta,
        Timestamp timestamp)
    {
        var tempFile = FilePair.GetTemp();
        try
        {
#if NET8_0_OR_GREATER
            await using var httpStream = await contentFunc(cancel);
            await using (var contentFileStream = FileEx.OpenWrite(tempFile.Content))
            await using (var metaFileStream = FileEx.OpenWrite(tempFile.Meta))
            {
#else
            using var httpStream = await contentFunc(cancel);
            using (var contentFileStream = FileEx.OpenWrite(tempFile.Content))
            using (var metaFileStream = FileEx.OpenWrite(tempFile.Meta))
            {
#endif
                await JsonSerializer.SerializeAsync(metaFileStream, meta, serializerOptions, cancel);
                await httpStream.CopyToAsync(contentFileStream, cancel);
            }

            return MoveToFinalLocation(timestamp, tempFile);
        }
        finally
        {
            tempFile.Delete();
        }
    }

    public FilePair AddItem(Stream content,
        MetaData meta,
        Timestamp timestamp)
    {
        var tempFile = FilePair.GetTemp();
        try
        {
            using (var contentFileStream = FileEx.OpenWrite(tempFile.Content))
            using (var metaFileStream = FileEx.OpenWrite(tempFile.Meta))
            using (var writer = new Utf8JsonWriter(metaFileStream, writerOptions))
            {
                JsonSerializer.Serialize(writer, meta, serializerOptions);
                content.CopyTo(contentFileStream);
            }

            return MoveToFinalLocation(timestamp, tempFile);
        }
        finally
        {
            tempFile.Delete();
        }
    }

    public Task<FilePair> StoreResponseAsync(
        HttpResponseMessage response, CacheKey key, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(key, response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        return AddItemAsync(cancel, c => response.Content.ReadAsStreamAsync(c), meta, timestamp);
    }

    public FilePair StoreResponse(
        HttpResponseMessage response, CacheKey key, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(key, response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        using var stream = response.Content.ReadAsStream(cancel);
        return AddItem(stream, meta, timestamp);
    }

    FilePair MoveToFinalLocation(Timestamp timestamp, FilePair tempFile)
    {
        tempFile.SetExpiry(timestamp.Expiry);

        var contentFile = Path.Combine(directory, timestamp.ContentFileName);
        var metaFile = Path.Combine(directory, timestamp.MetaFileName);

        try
        {
            File.Move(tempFile.Content, contentFile, true);
            File.Move(tempFile.Meta, metaFile, true);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            //Failed to move files, so use temp files instead
            var newName = Path.Combine(directory, Path.GetFileNameWithoutExtension(contentFile) + Guid.NewGuid());

            var newMeta = $"{newName}.json";
            File.Move(tempFile.Meta, newMeta, true);
            if (File.Exists(tempFile.Content))
            {
                var newContent = $"{newName}.bin";
                File.Move(tempFile.Content, newContent, true);
                return new(newContent, newMeta);
            }

            return new(contentFile, newMeta);
        }

        var pair = new FilePair(contentFile, metaFile);
        PurgeCopiesStoredBefore(GetCopies(timestamp.UriHash), pair.GetStoredTime());
        return pair;
    }

    public static HttpResponseMessage BuildResponseFromCache(FilePair file)
    {
        var response = new HttpResponseMessage
        {
            Content = new StreamContent(FileEx.OpenRead(file.Content))
        };
        MetaData.ApplyToResponse(file.Meta, response);
        return response;
    }

    // A 304 freshens the stored response https://www.rfc-editor.org/rfc/rfc9111#name-freshening-stored-responses
    // The expiry is recomputed from the stored headers, updated with any the 304 carries. Only the expiry is
    // written: the meta file's write time records when the entry was stored, so the meta file is not rewritten.
    public static void RefreshExpiry(FilePair file, HttpResponseMessage notModified)
    {
        try
        {
            using var stored = new HttpResponseMessage
            {
                Content = new ByteArrayContent([])
            };
            MetaData.ApplyToResponse(file.Meta, stored);
            file.SetExpiry(GetRefreshedExpiry(stored, notModified));
        }
        catch (Exception exception)
        {
            LogRefreshFailure(file, exception);
        }
    }

    public static async Task RefreshExpiryAsync(FilePair file, HttpResponseMessage notModified)
    {
        try
        {
            using var stored = new HttpResponseMessage
            {
                Content = new ByteArrayContent([])
            };
            await MetaData.ApplyToResponseAsync(file.Meta, stored);
            file.SetExpiry(GetRefreshedExpiry(stored, notModified));
        }
        catch (Exception exception)
        {
            LogRefreshFailure(file, exception);
        }
    }

    static DateTimeOffset? GetRefreshedExpiry(HttpResponseMessage stored, HttpResponseMessage notModified)
    {
        ReplaceHeaders(stored.Headers, notModified.Headers);
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (notModified.Content != null)
        {
            ReplaceHeaders(stored.Content.Headers, notModified.Content.Headers);
        }

        return stored.GetExpiry(DateTimeOffset.UtcNow);
    }

    static void ReplaceHeaders(HttpHeaders target, HttpHeaders source)
    {
        foreach (var header in source)
        {
            target.Remove(header.Key);
            target.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    // Failing to refresh the expiry must not fail the request that the 304 confirmed.
    // The entry stays expired, so the next use revalidates again.
    static void LogRefreshFailure(FilePair file, Exception exception) =>
        HttpCache.LogError($"Could not refresh expiry. Path: {file.Content}. Error: {exception.Message}");

    public static bool ShouldReturnStaleIfError(bool staleIfError, Exception exception, Cancel cancel) =>
        (
            exception is HttpRequestException ||
            (exception is TaskCanceledException &&
             !cancel.IsCancellationRequested)
        )
        && staleIfError;

    // Runs on a thread pool thread, where an unhandled exception would end the process.
    void PurgeOldAndReschedule()
    {
        try
        {
            purgeOldAction();
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not purge old items. Directory: {directory}. Error: {exception.Message}");
        }

        try
        {
            timer.Change(purgeInterval, ignoreTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed while purging
        }
    }

    public void Purge()
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.bin"))
        {
            var pair = FilePair.FromContentFile(file);
            pair.PurgeItem();
        }
    }

    public void PurgeOld()
    {
        foreach (var file in Directory
            .EnumerateFiles(directory, "*_*_*.bin")
            .OrderByDescending(File.GetLastAccessTime)
            .Skip(maxEntries))
        {
            var pair = FilePair.FromContentFile(file);
            pair.PurgeItem();
        }
    }

    public void Dispose()
    {
        timer.Dispose();
        activeDirectories.TryRemove(directory, out _);
    }

    public ValueTask DisposeAsync()
    {
        activeDirectories.TryRemove(directory, out _);
#if NET8_0_OR_GREATER
        return timer.DisposeAsync();
#else
        timer.Dispose();
        return default;
#endif
    }
}
