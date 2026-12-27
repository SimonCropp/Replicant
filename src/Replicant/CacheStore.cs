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

    // Selects the stored response for a request https://www.rfc-editor.org/rfc/rfc9111#section-4.1
    // The headers are only asked for when a response for the key varies on them.
    public CacheMatch? FindMatch(CacheKey key, Func<RequestHeaders> getHeaders)
    {
        FilePair? plain = null;
        foreach (var (pair, variant) in GetVariants(key))
        {
            if (variant == null)
            {
                plain = pair;
                continue;
            }

            // What to compare is read from each response, since a server can change what it varies on
            if (TryReadMeta(pair) is { } meta &&
                getHeaders().GetVariant(key, Vary.FromMeta(meta)) == variant)
            {
                return new(pair);
            }
        }

        // Only used when no variant matches. The server can leave out Vary when a request does not have the
        // header, so this can be an answer to such a request.
        return plain == null ? null : MatchPlain(plain.Value, key);
    }

    // A response stored without a variant answers every request for the key
    static CacheMatch? MatchPlain(FilePair pair, CacheKey key)
    {
        if (TryReadMeta(pair) is not { } meta)
        {
            return new(pair);
        }

        if (key.RejectsHeadResponse &&
            IsHeadResponse(pair, meta))
        {
            TryPurge(pair);
            return null;
        }

        var vary = Vary.FromMeta(meta);
        if (vary.IsAny)
        {
            return new(pair, mustConfirm: true, canConfirm: !Timestamp.FromPath(pair.Content).Etag.IsEmpty);
        }

        // It varies, but the request it answered is not known: it was stored by a version that did not record
        // that, or by AddItem. A 304 would make it fresh for every request again, so it is replaced instead.
        return new(pair, canConfirm: vary.IsEmpty);
    }

    static MetaData? TryReadMeta(FilePair pair)
    {
        try
        {
            return MetaData.ReadMeta(pair.Meta);
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not read metadata. Path: {pair.Meta}. Error: {exception.Message}");
            return null;
        }
    }

    // HEAD and GET used to share a key, so an entry written then can hold a HEAD response where a GET finds it.
    // No content but a Content-Length above zero means it answered a HEAD. A HEAD response that had no
    // Content-Length looks the same as an empty GET response, so it is not detected.
    static bool IsHeadResponse(FilePair pair, MetaData meta)
    {
        try
        {
            if (new FileInfo(pair.Content).Length != 0)
            {
                return false;
            }

            return meta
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

    // The newest copy of each variant for the key, newest first. The older copies are purged.
    List<(FilePair pair, string? variant)> GetVariants(CacheKey key)
    {
        var variants = new List<(FilePair pair, string? variant, DateTime stored)>();
        var hash = key.KeyHash;
        // The longer hash of a request with content could start with the hash of one without
        var groups = Directory
            .EnumerateFiles(directory, $"{hash}*.bin")
            .Where(_ => Path.GetFileName(_)[hash.Length] is '_' or '-')
            .GroupBy(GetVariant);
        foreach (var group in groups)
        {
            var copies = WithStoredTime(group);
            var newest = copies.MaxBy(_ => _.stored);
            PurgeCopiesStoredBefore(copies, newest.stored);
            variants.Add((newest.pair, group.Key, newest.stored));
        }

        return variants
            .OrderByDescending(_ => _.stored)
            .Select(_ => (_.pair, _.variant))
            .ToList();
    }

    static string? GetVariant(string path)
    {
        var name = Path.GetFileName(path);
        var hash = name[..name.IndexOf('_')];
        var separator = hash.IndexOf('-');
        return separator == -1 ? null : hash[(separator + 1)..];
    }

    // What the file names of a response start with. A response with a Vary header gets the variant too, so that
    // responses to different requests are kept side by side.
    // There are no request headers when the response is from AddItem, and then it answers every request.
    static string GetFileHash(HttpResponseMessage response, CacheKey key, RequestHeaders? headers)
    {
        var vary = Vary.FromResponse(response);
        if (headers == null || vary.IsEmpty || vary.IsAny)
        {
            return key.KeyHash;
        }

        return $"{key.KeyHash}-{headers.GetVariant(key, vary)}";
    }

    // Each stored response gets a file name from its Last-Modified and ETag, so storing a newer
    // response for a key does not replace the older copy. Order the copies by when they were stored.
    static List<(FilePair pair, DateTime stored)> WithStoredTime(IEnumerable<string> contentFiles) =>
        contentFiles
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

    // An item from AddItem answers every request, so the variants stored before it must not be used instead
    public void PurgeVariants(CacheKey key, FilePair added)
    {
        var stored = added.GetStoredTime();
        foreach (var variant in WithStoredTime(Directory.EnumerateFiles(directory, $"{key.KeyHash}-*.bin")))
        {
            if (variant.stored <= stored)
            {
                TryPurge(variant.pair);
            }
        }
    }

    // The new response can be stored as another variant than the one it replaces, and then storing it leaves the old one
    public static void PurgeReplaced(FilePair replaced, FilePair replacement)
    {
        if (replaced.Content != replacement.Content &&
            File.Exists(replaced.Content))
        {
            TryPurge(replaced);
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
        HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(GetFileHash(response, key, headers), response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        return AddItemAsync(cancel, c => response.Content.ReadAsStreamAsync(c), meta, timestamp);
    }

    public FilePair StoreResponse(
        HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(GetFileHash(response, key, headers), response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        using var stream = response.Content.ReadAsStream(cancel);
        return AddItem(stream, meta, timestamp);
    }

    FilePair MoveToFinalLocation(Timestamp timestamp, FilePair tempFile)
    {
        tempFile.SetExpiry(timestamp.Expiry);

        // Without its ETag the entry is revalidated using only If-Modified-Since
        if (FileEx.IsTooLong(Path.Combine(directory, timestamp.MetaFileName)))
        {
            timestamp = timestamp.WithoutEtag();
        }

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
        var copies = WithStoredTime(Directory.EnumerateFiles(directory, $"{timestamp.UriHash}_*.bin"));
        PurgeCopiesStoredBefore(copies, pair.GetStoredTime());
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
        // The response now varies on a header that it did not when it was stored, so it cannot be told which
        // requests it answers. Leave it expired, so each use asks the server.
        if (Vary.FromResponse(notModified).Names
            .Except(Vary.FromResponse(stored).Names)
            .Any())
        {
            return DateTimeOffset.MinValue;
        }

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
        PurgeCutOff();

        foreach (var file in Directory
            .EnumerateFiles(directory, "*_*_*.bin")
            .OrderByDescending(File.GetLastAccessTime)
            .Skip(maxEntries))
        {
            var pair = FilePair.FromContentFile(file);
            pair.PurgeItem();
        }
    }

    // Older versions could store one of these for every request, and nothing else removes them
    void PurgeCutOff()
    {
        foreach (var file in Directory
            .EnumerateFiles(directory, "*.bin")
            .Where(Timestamp.IsCutOff))
        {
            var pair = FilePair.FromContentFile(file);
            if (pair.Exists())
            {
                TryPurge(pair);
            }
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
