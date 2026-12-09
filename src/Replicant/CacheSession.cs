class CacheSession(CacheStore store, bool staleIfError, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false, bool throwOnError = true)
{
    public async Task<(bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response)> ProcessAsync(
        Uri uri,
        Func<Timestamp?, Task<HttpResponseMessage>> sendAsync,
        Cancel cancel)
    {
        var existingFile = store.FindContentFileForUri(uri);

        if (existingFile == null)
        {
            var response = maxRetries > 0
                ? await Retry.SendAsync(sendAsync, null, maxRetries, cancel)
                : await sendAsync(null);
            return await StoreNewResponseAsync(response, uri, cancel);
        }

        return await RevalidateAsync(existingFile.Value, uri, sendAsync, cancel);
    }

    public (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) Process(
        Uri uri,
        Func<Timestamp?, HttpResponseMessage> send,
        Cancel cancel)
    {
        var existingFile = store.FindContentFileForUri(uri);

        if (existingFile == null)
        {
            var response = maxRetries > 0
                ? Retry.Send(send, null, maxRetries)
                : send(null);
            return StoreNewResponse(response, uri, cancel);
        }

        return Revalidate(existingFile.Value, uri, send, cancel);
    }

    async Task<(bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response)> RevalidateAsync(
        FilePair existingFile,
        Uri uri,
        Func<Timestamp?, Task<HttpResponseMessage>> sendAsync,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = Timestamp.FromPath(existingFile.Content);

        if (IsFresh(existingFile, timestamp, now))
        {
            return (false, false, existingFile, null);
        }

        HttpResponseMessage response;
        try
        {
            response = maxRetries > 0
                ? await Retry.SendAsync(sendAsync, timestamp, maxRetries, cancel)
                : await sendAsync(timestamp);
        }
        catch (Exception exception)
        {
            if (CacheStore.ShouldReturnStaleIfError(staleIfError, exception, cancel))
            {
                return (true, false, existingFile, null);
            }

            throw;
        }

        var (stored, resultFile) = await HandleCacheStatusAsync(response, existingFile, uri, cancel);
        return resultFile == null
            ? (true, stored, null, response)
            : (true, stored, resultFile, null);
    }

    (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) Revalidate(
        FilePair existingFile,
        Uri uri,
        Func<Timestamp?, HttpResponseMessage> send,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = Timestamp.FromPath(existingFile.Content);

        if (IsFresh(existingFile, timestamp, now))
        {
            return (false, false, existingFile, null);
        }

        HttpResponseMessage response;
        try
        {
            response = maxRetries > 0
                ? Retry.Send(send, timestamp, maxRetries)
                : send(timestamp);
        }
        catch (Exception exception)
        {
            if (CacheStore.ShouldReturnStaleIfError(staleIfError, exception, cancel))
            {
                return (true, false, existingFile, null);
            }

            throw;
        }

        var (stored, resultFile) = HandleCacheStatus(response, existingFile, uri, cancel);
        return resultFile == null
            ? (true, stored, null, response)
            : (true, stored, resultFile, null);
    }

    // No expiry (null) means no freshness information, so revalidate
    bool IsFresh(FilePair existingFile, Timestamp timestamp, DateTimeOffset now)
    {
        if (alwaysRevalidate)
        {
            return false;
        }

        if (timestamp.Expiry > now)
        {
            return true;
        }

        return minFreshness != null &&
               existingFile.GetStoredTime() + minFreshness > now;
    }

    async Task<(bool stored, FilePair? file)> HandleCacheStatusAsync(
        HttpResponseMessage response, FilePair existingFile, Uri uri, Cancel cancel)
    {
        var status = response.GetCacheStatus(staleIfError, cache404, throwOnError);
        switch (status)
        {
            case CacheStatus.Hit:
            {
                using (response)
                {
                    await CacheStore.RefreshExpiryAsync(existingFile, response);
                    return (false, existingFile);
                }
            }
            case CacheStatus.UseStaleDueToError:
            {
                response.Dispose();
                return (false, existingFile);
            }
            case CacheStatus.Stored:
            case CacheStatus.Revalidate:
            {
                using (response)
                {
                    return (true, await store.StoreResponseAsync(response, uri, cancel));
                }
            }
            case CacheStatus.NoStore:
            case CacheStatus.Error:
            {
                return (false, null);
            }
            default:
            {
                response.Dispose();
                throw new ArgumentOutOfRangeException();
            }
        }
    }

    (bool stored, FilePair? file) HandleCacheStatus(
        HttpResponseMessage response, FilePair existingFile, Uri uri, Cancel cancel)
    {
        var status = response.GetCacheStatus(staleIfError, cache404, throwOnError);
        switch (status)
        {
            case CacheStatus.Hit:
            {
                using (response)
                {
                    CacheStore.RefreshExpiry(existingFile, response);
                    return (false, existingFile);
                }
            }
            case CacheStatus.UseStaleDueToError:
            {
                response.Dispose();
                return (false, existingFile);
            }
            case CacheStatus.Stored:
            case CacheStatus.Revalidate:
            {
                using (response)
                {
                    return (true, store.StoreResponse(response, uri, cancel));
                }
            }
            case CacheStatus.NoStore:
            case CacheStatus.Error:
            {
                return (false, null);
            }
            default:
            {
                response.Dispose();
                throw new ArgumentOutOfRangeException();
            }
        }
    }

    async Task<(bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response)> StoreNewResponseAsync(
        HttpResponseMessage response, Uri uri, Cancel cancel)
    {
        if (!response.IsSuccessStatusCode &&
            (!cache404 || response.StatusCode != HttpStatusCode.NotFound))
        {
            if (!throwOnError)
            {
                return (true, false, null, response);
            }

            response.EnsureSuccess();
        }

        if (response.IsNoStore())
        {
            return (true, false, null, response);
        }

        using (response)
        {
            return (true, true, await store.StoreResponseAsync(response, uri, cancel), null);
        }
    }

    (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) StoreNewResponse(
        HttpResponseMessage response, Uri uri, Cancel cancel)
    {
        if (!response.IsSuccessStatusCode &&
            (!cache404 || response.StatusCode != HttpStatusCode.NotFound))
        {
            if (!throwOnError)
            {
                return (true, false, null, response);
            }

            response.EnsureSuccess();
        }

        if (response.IsNoStore())
        {
            return (true, false, null, response);
        }

        using (response)
        {
            return (true, true, store.StoreResponse(response, uri, cancel), null);
        }
    }

    public void Purge() => store.Purge();

    public void PurgeOld() => store.PurgeOld();

    public void Dispose() => store.Dispose();

    public ValueTask DisposeAsync() => store.DisposeAsync();
}
