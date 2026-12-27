class CacheStore
{
    static ConcurrentDictionary<string, byte> activeDirectories = new(StringComparer.OrdinalIgnoreCase);

    string directory;
    int maxEntries;
    Timer timer;
    Action purgeOldAction;
    TimeSpan purgeInterval;

    // Finding, adding and removing the files of an entry take several steps, so requests for the same key take
    // turns. Each lock is shared by some of the keys. It is only held to work with files in the cache directory,
    // never while waiting for the server or getting a client from the caller.
    object[] locks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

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

    // The files of an entry are named after the hash of its key, so either gives the same lock
    object GetLock(string name) =>
        locks[(name[0] * 31 + name[1]) % locks.Length];

    object GetLock(FilePair pair) =>
        GetLock(Path.GetFileName(pair.Content));

    // Selects the stored response for a request https://www.rfc-editor.org/rfc/rfc9111#section-4.1
    // The headers are only asked for when a response for the key varies on them.
    // The caller must dispose the entry.
    public CacheMatch? FindMatch(CacheKey key, Func<RequestHeaders> getHeaders)
    {
        lock (GetLock(key.KeyHash))
        {
            var variants = GetVariants(key);
            if (variants.All(_ => _.variant == null))
            {
                return SelectMatch(variants, key, null);
            }
        }

        // Can call the clientFunc of the caller, which can take any time, so not while holding the lock
        var headers = getHeaders();
        lock (GetLock(key.KeyHash))
        {
            return SelectMatch(GetVariants(key), key, headers);
        }
    }

    static CacheMatch? SelectMatch(List<(FilePair pair, string? variant)> variants, CacheKey key, RequestHeaders? headers)
    {
        FilePair? plain = null;
        foreach (var (pair, variant) in variants)
        {
            if (variant == null)
            {
                plain = pair;
                continue;
            }

            // What to compare is read from each response, since a server can change what it varies on
            if (TryReadMeta(pair) is { } meta &&
                headers!.GetVariant(key, Vary.FromMeta(meta)) == variant)
            {
                return TryOpen(pair, meta) is { } entry ? new(entry) : null;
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
            return null;
        }

        if (key.RejectsHeadResponse &&
            IsHeadResponse(pair, meta))
        {
            pair.PurgeItem();
            return null;
        }

        if (TryOpen(pair, meta) is not { } entry)
        {
            return null;
        }

        var vary = Vary.FromMeta(meta);
        if (vary.IsAny)
        {
            return new(entry, mustConfirm: true, canConfirm: !Timestamp.FromPath(pair.Content).Etag.IsEmpty);
        }

        // It varies, but the request it answered is not known: it was stored by a version that did not record
        // that, or by AddItem. A 304 would make it fresh for every request again, so it is replaced instead.
        return new(entry, canConfirm: vary.IsEmpty);
    }

    // An entry that can't be read is not used. The response to the request then replaces it.
    static CacheEntry? TryOpen(FilePair pair, MetaData meta)
    {
        try
        {
            return new(pair, FileEx.OpenRead(pair.Content), meta);
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not open content. Path: {pair.Content}. Error: {exception.Message}");
            return null;
        }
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

    // The newest copy of each variant for the key, newest first. The other copies are purged.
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
            if (KeepNewest(group) is var (pair, stored))
            {
                variants.Add((pair, group.Key, stored));
            }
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
    // response for a key does not replace the older copy. Keeps the copy that was stored last, and purges the rest.
    // Copies can be stored so close together that they have the same time. Then the one just added is the newest.
    static (FilePair pair, DateTime stored)? KeepNewest(IEnumerable<string> contentFiles, FilePair? added = null)
    {
        (FilePair pair, DateTime stored)? newest = null;
        foreach (var file in contentFiles.ToList())
        {
            var pair = FilePair.FromContentFile(file);
            var stored = pair.GetStoredTime();
            // An older version could leave content without its metadata, which can't be used
            if (FilePair.IsMissing(stored))
            {
                pair.PurgeItem();
                continue;
            }

            if (newest is var (previous, previousStored))
            {
                if (stored < previousStored ||
                    (stored == previousStored && pair.Content != added?.Content))
                {
                    pair.PurgeItem();
                    continue;
                }

                previous.PurgeItem();
            }

            newest = (pair, stored);
        }

        return newest;
    }

    // An item from AddItem answers every request, so the variants stored before it must not be used instead
    public void PurgeVariants(CacheKey key, FilePair added)
    {
        lock (GetLock(key.KeyHash))
        {
            var stored = added.GetStoredTime();
            foreach (var file in Directory.EnumerateFiles(directory, $"{key.KeyHash}-*.bin"))
            {
                var variant = FilePair.FromContentFile(file);
                if (variant.GetStoredTime() <= stored)
                {
                    variant.PurgeItem();
                }
            }
        }
    }

    // The new response can be stored as another variant than the one it replaces, and then storing it leaves the old one
    void PurgeReplaced(FilePair replaced, FilePair replacement)
    {
        if (GetVariant(replaced.Content) != GetVariant(replacement.Content))
        {
            lock (GetLock(replaced))
            {
                replaced.PurgeItem();
            }
        }
    }

    // The caller must dispose the entry
    public async Task<CacheEntry> AddItemAsync(
        Cancel cancel,
        Func<Cancel, Task<Stream>> contentFunc,
        MetaData meta,
        Timestamp timestamp)
    {
        var tempFile = FilePair.GetTemp(directory);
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

            return MoveToFinalLocation(timestamp, tempFile, meta);
        }
        finally
        {
            tempFile.Delete();
        }
    }

    // The caller must dispose the entry
    public CacheEntry AddItem(Stream content,
        MetaData meta,
        Timestamp timestamp)
    {
        var tempFile = FilePair.GetTemp(directory);
        try
        {
            using (var contentFileStream = FileEx.OpenWrite(tempFile.Content))
            using (var metaFileStream = FileEx.OpenWrite(tempFile.Meta))
            using (var writer = new Utf8JsonWriter(metaFileStream, writerOptions))
            {
                JsonSerializer.Serialize(writer, meta, serializerOptions);
                content.CopyTo(contentFileStream);
            }

            return MoveToFinalLocation(timestamp, tempFile, meta);
        }
        finally
        {
            tempFile.Delete();
        }
    }

    // Stores the response in place of the entry that the request was meant to confirm
    public async Task<CacheEntry> ReplaceAsync(
        CacheEntry existing, HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var entry = await StoreResponseAsync(response, key, headers, cancel);
        PurgeReplaced(existing.File, entry.File);
        return entry;
    }

    public CacheEntry Replace(
        CacheEntry existing, HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var entry = StoreResponse(response, key, headers, cancel);
        PurgeReplaced(existing.File, entry.File);
        return entry;
    }

    public Task<CacheEntry> StoreResponseAsync(
        HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(GetFileHash(response, key, headers), response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        return AddItemAsync(cancel, c => response.Content.ReadAsStreamAsync(c), meta, timestamp);
    }

    public CacheEntry StoreResponse(
        HttpResponseMessage response, CacheKey key, RequestHeaders? headers, Cancel cancel)
    {
        var timestamp = Timestamp.FromResponse(GetFileHash(response, key, headers), response);
        var meta = MetaData.FromEnumerables(
            key.Uri.AbsoluteUri, response.Headers, response.Content.Headers, response.TrailingHeaders(), response.StatusCode);
        using var stream = response.Content.ReadAsStream(cancel);
        return AddItem(stream, meta, timestamp);
    }

    CacheEntry MoveToFinalLocation(Timestamp timestamp, FilePair tempFile, MetaData meta)
    {
        // Without its ETag the entry is revalidated using only If-Modified-Since
        if (FileEx.IsTooLong(Path.Combine(directory, timestamp.MetaFileName)))
        {
            timestamp = timestamp.WithoutEtag();
        }

        // Opened before anything else can find it, and so purge it
        var content = FileEx.OpenRead(tempFile.Content);
        try
        {
            lock (GetLock(timestamp.UriHash))
            {
                var pair = MoveToFinalLocation(timestamp, tempFile);
                pair.SetExpiry(timestamp.Expiry);
                KeepNewest(Directory.EnumerateFiles(directory, $"{timestamp.UriHash}_*.bin"), pair);
                return new(pair, content, meta);
            }
        }
        catch
        {
            content.Dispose();
            throw;
        }
    }

    FilePair MoveToFinalLocation(Timestamp timestamp, FilePair tempFile)
    {
        var contentFile = Path.Combine(directory, timestamp.ContentFileName);
        var metaFile = Path.Combine(directory, timestamp.MetaFileName);

        try
        {
            // Windows can delete a file that is being read, but not replace it
            new FilePair(contentFile, metaFile).Delete();
            // The content last, so that it is never found without its metadata
            File.Move(tempFile.Meta, metaFile, true);
            File.Move(tempFile.Content, contentFile, true);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            //Failed to move files, so use temp files instead
            var newName = Path.Combine(directory, Path.GetFileNameWithoutExtension(contentFile) + Guid.NewGuid());

            var newMeta = $"{newName}.json";
            File.Move(File.Exists(tempFile.Meta) ? tempFile.Meta : metaFile, newMeta, true);
            var newContent = $"{newName}.bin";
            File.Move(tempFile.Content, newContent, true);
            return new(newContent, newMeta);
        }

        return new(contentFile, metaFile);
    }

    // A 304 freshens the stored response https://www.rfc-editor.org/rfc/rfc9111#name-freshening-stored-responses
    // The expiry is recomputed from the stored headers, updated with any the 304 carries. Only the expiry is
    // written: the meta file's write time records when the entry was stored, so the meta file is not rewritten.
    public void RefreshExpiry(CacheEntry entry, HttpResponseMessage notModified)
    {
        try
        {
            using var stored = new HttpResponseMessage
            {
                Content = new ByteArrayContent([])
            };
            entry.Meta.ApplyToResponse(stored);
            var expiry = GetRefreshedExpiry(stored, notModified);
            lock (GetLock(entry.File))
            {
                entry.File.SetExpiry(expiry);
            }
        }
        catch (FileNotFoundException)
        {
            // Purged or replaced while the server was asked, so there is nothing to refresh
        }
        catch (Exception exception)
        {
            // Failing to refresh the expiry must not fail the request that the 304 confirmed.
            // The entry stays expired, so the next use revalidates again.
            HttpCache.LogError($"Could not refresh expiry. Path: {entry.File.Content}. Error: {exception.Message}");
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
            Purge(file);
        }
    }

    public void PurgeOld()
    {
        PurgeCutOff();
        PurgeAbandoned();

        foreach (var file in Directory
            .EnumerateFiles(directory, "*_*_*.bin")
            .OrderByDescending(File.GetLastAccessTime)
            .Skip(maxEntries))
        {
            Purge(file);
        }
    }

    void Purge(string file)
    {
        var pair = FilePair.FromContentFile(file);
        lock (GetLock(pair))
        {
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
            if (FilePair.FromContentFile(file).Exists())
            {
                Purge(file);
            }
        }
    }

    // Left when the process ended while it stored a response. The age makes sure that they are not in use.
    void PurgeAbandoned()
    {
        var limit = DateTime.UtcNow.AddDays(-1);
        foreach (var file in Directory
            .EnumerateFiles(directory, $"*{FilePair.TempExtension}")
            .Where(_ => File.GetLastWriteTimeUtc(_) < limit))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception)
            {
                HttpCache.LogError($"Could not delete temporary file. Path: {file}. Error: {exception.Message}");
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
