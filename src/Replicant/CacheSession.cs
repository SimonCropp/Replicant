class CacheSession(CacheStore store, bool staleIfError, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false, bool throwOnError = true)
{
    // getHeaders returns the headers of the last request sent, or of the request about to be sent
    public async Task<(bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response)> ProcessAsync(
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, Task<HttpResponseMessage>> sendAsync,
        Cancel cancel)
    {
        var match = store.FindMatch(key, getHeaders);

        if (match == null)
        {
            var response = maxRetries > 0
                ? await Retry.SendAsync(sendAsync, null, maxRetries, cancel)
                : await sendAsync(null);
            return await StoreNewResponseAsync(response, key, getHeaders, cancel);
        }

        return await RevalidateAsync(match.Value, key, getHeaders, sendAsync, cancel);
    }

    public (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) Process(
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, HttpResponseMessage> send,
        Cancel cancel)
    {
        var match = store.FindMatch(key, getHeaders);

        if (match == null)
        {
            var response = maxRetries > 0
                ? Retry.Send(send, null, maxRetries)
                : send(null);
            return StoreNewResponse(response, key, getHeaders, cancel);
        }

        return Revalidate(match.Value, key, getHeaders, send, cancel);
    }

    async Task<(bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response)> RevalidateAsync(
        CacheMatch match,
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, Task<HttpResponseMessage>> sendAsync,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var existingFile = match.File;
        var timestamp = Timestamp.FromPath(existingFile.Content);

        if (IsFresh(match, timestamp, now))
        {
            return (false, false, existingFile, null);
        }

        var useStale = staleIfError && !match.MustConfirm;
        Timestamp? condition = match.CanConfirm ? timestamp : null;
        HttpResponseMessage response;
        try
        {
            response = maxRetries > 0
                ? await Retry.SendAsync(sendAsync, condition, maxRetries, cancel)
                : await sendAsync(condition);
        }
        catch (Exception exception)
        {
            if (CacheStore.ShouldReturnStaleIfError(useStale, exception, cancel))
            {
                return (true, false, existingFile, null);
            }

            throw;
        }

        if (IsUnrelatedNotModified(response, match))
        {
            return await StoreNewResponseAsync(response, key, getHeaders, cancel);
        }

        var (stored, resultFile) = await HandleCacheStatusAsync(response, existingFile, key, getHeaders, useStale, cancel);
        return resultFile == null
            ? (true, stored, null, response)
            : (true, stored, resultFile, null);
    }

    (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) Revalidate(
        CacheMatch match,
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, HttpResponseMessage> send,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var existingFile = match.File;
        var timestamp = Timestamp.FromPath(existingFile.Content);

        if (IsFresh(match, timestamp, now))
        {
            return (false, false, existingFile, null);
        }

        var useStale = staleIfError && !match.MustConfirm;
        Timestamp? condition = match.CanConfirm ? timestamp : null;
        HttpResponseMessage response;
        try
        {
            response = maxRetries > 0
                ? Retry.Send(send, condition, maxRetries)
                : send(condition);
        }
        catch (Exception exception)
        {
            if (CacheStore.ShouldReturnStaleIfError(useStale, exception, cancel))
            {
                return (true, false, existingFile, null);
            }

            throw;
        }

        if (IsUnrelatedNotModified(response, match))
        {
            return StoreNewResponse(response, key, getHeaders, cancel);
        }

        var (stored, resultFile) = HandleCacheStatus(response, existingFile, key, getHeaders, useStale, cancel);
        return resultFile == null
            ? (true, stored, null, response)
            : (true, stored, resultFile, null);
    }

    // No expiry (null) means no freshness information, so revalidate
    bool IsFresh(CacheMatch match, Timestamp timestamp, DateTimeOffset now)
    {
        if (alwaysRevalidate || match.MustConfirm)
        {
            return false;
        }

        if (timestamp.Expiry > now)
        {
            return true;
        }

        return minFreshness != null &&
               match.File.GetStoredTime() + minFreshness > now;
    }

    // Without conditional headers from the cache, a 304 answers conditional headers that the caller added.
    // It says nothing about the stored response, so it is handled as if there was none.
    static bool IsUnrelatedNotModified(HttpResponseMessage response, CacheMatch match) =>
        !match.CanConfirm &&
        response.IsNotModified();

    async Task<(bool stored, FilePair? file)> HandleCacheStatusAsync(
        HttpResponseMessage response, FilePair existingFile, CacheKey key, Func<RequestHeaders> getHeaders, bool useStale, Cancel cancel)
    {
        var status = response.GetCacheStatus(useStale, cache404, throwOnError);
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
                    var file = await store.StoreResponseAsync(response, key, getHeaders(), cancel);
                    CacheStore.PurgeReplaced(existingFile, file);
                    return (true, file);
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
        HttpResponseMessage response, FilePair existingFile, CacheKey key, Func<RequestHeaders> getHeaders, bool useStale, Cancel cancel)
    {
        var status = response.GetCacheStatus(useStale, cache404, throwOnError);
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
                    var file = store.StoreResponse(response, key, getHeaders(), cancel);
                    CacheStore.PurgeReplaced(existingFile, file);
                    return (true, file);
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
        HttpResponseMessage response, CacheKey key, Func<RequestHeaders> getHeaders, Cancel cancel)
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

        if (response.IsNotStorable())
        {
            return (true, false, null, response);
        }

        using (response)
        {
            return (true, true, await store.StoreResponseAsync(response, key, getHeaders(), cancel), null);
        }
    }

    (bool revalidated, bool stored, FilePair? file, HttpResponseMessage? response) StoreNewResponse(
        HttpResponseMessage response, CacheKey key, Func<RequestHeaders> getHeaders, Cancel cancel)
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

        if (response.IsNotStorable())
        {
            return (true, false, null, response);
        }

        using (response)
        {
            return (true, true, store.StoreResponse(response, key, getHeaders(), cancel), null);
        }
    }

    public void Purge() => store.Purge();

    public void PurgeOld() => store.PurgeOld();

    public void Dispose() => store.Dispose();

    public ValueTask DisposeAsync() => store.DisposeAsync();
}
