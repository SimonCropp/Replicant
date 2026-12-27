class CacheSession(CacheStore store, bool staleIfError, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false, bool throwOnError = true)
{
    // getHeaders returns the headers of the last request sent, or of the request about to be sent.
    // The caller must dispose the entry.
    public async Task<(bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response)> ProcessAsync(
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

        var existing = match.Value.Entry;
        CacheEntry? returned = null;
        try
        {
            var result = await RevalidateAsync(match.Value, key, getHeaders, sendAsync, cancel);
            returned = result.entry;
            return result;
        }
        finally
        {
            if (returned != existing)
            {
                existing.Dispose();
            }
        }
    }

    public (bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response) Process(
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

        var existing = match.Value.Entry;
        CacheEntry? returned = null;
        try
        {
            var result = Revalidate(match.Value, key, getHeaders, send, cancel);
            returned = result.entry;
            return result;
        }
        finally
        {
            if (returned != existing)
            {
                existing.Dispose();
            }
        }
    }

    async Task<(bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response)> RevalidateAsync(
        CacheMatch match,
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, Task<HttpResponseMessage>> sendAsync,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = match.Entry;

        if (IsFresh(match, now))
        {
            return (false, false, existing, null);
        }

        var useStale = staleIfError && !match.MustConfirm;
        Timestamp? condition = match.CanConfirm ? match.Timestamp : null;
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
                return (true, false, existing, null);
            }

            throw;
        }

        if (IsUnrelatedNotModified(response, match))
        {
            return await StoreNewResponseAsync(response, key, getHeaders, cancel);
        }

        var (stored, entry) = await HandleCacheStatusAsync(response, existing, key, getHeaders, useStale, cancel);
        return entry == null
            ? (true, stored, null, response)
            : (true, stored, entry, null);
    }

    (bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response) Revalidate(
        CacheMatch match,
        CacheKey key,
        Func<RequestHeaders> getHeaders,
        Func<Timestamp?, HttpResponseMessage> send,
        Cancel cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = match.Entry;

        if (IsFresh(match, now))
        {
            return (false, false, existing, null);
        }

        var useStale = staleIfError && !match.MustConfirm;
        Timestamp? condition = match.CanConfirm ? match.Timestamp : null;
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
                return (true, false, existing, null);
            }

            throw;
        }

        if (IsUnrelatedNotModified(response, match))
        {
            return StoreNewResponse(response, key, getHeaders, cancel);
        }

        var (stored, entry) = HandleCacheStatus(response, existing, key, getHeaders, useStale, cancel);
        return entry == null
            ? (true, stored, null, response)
            : (true, stored, entry, null);
    }

    // No expiry (null) means no freshness information, so revalidate
    bool IsFresh(CacheMatch match, DateTimeOffset now)
    {
        if (alwaysRevalidate || match.MustConfirm)
        {
            return false;
        }

        if (match.Timestamp.Expiry > now)
        {
            return true;
        }

        return minFreshness != null &&
               match.Stored + minFreshness > now;
    }

    // Without conditional headers from the cache, a 304 answers conditional headers that the caller added.
    // It says nothing about the stored response, so it is handled as if there was none.
    static bool IsUnrelatedNotModified(HttpResponseMessage response, CacheMatch match) =>
        !match.CanConfirm &&
        response.IsNotModified();

    async Task<(bool stored, CacheEntry? entry)> HandleCacheStatusAsync(
        HttpResponseMessage response, CacheEntry existing, CacheKey key, Func<RequestHeaders> getHeaders, bool useStale, Cancel cancel)
    {
        var status = response.GetCacheStatus(useStale, cache404, throwOnError);
        switch (status)
        {
            case CacheStatus.Hit:
            {
                using (response)
                {
                    store.RefreshExpiry(existing, response);
                    return (false, existing);
                }
            }
            case CacheStatus.UseStaleDueToError:
            {
                response.Dispose();
                return (false, existing);
            }
            case CacheStatus.Stored:
            case CacheStatus.Revalidate:
            {
                using (response)
                {
                    return (true, await store.ReplaceAsync(existing, response, key, getHeaders(), cancel));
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

    (bool stored, CacheEntry? entry) HandleCacheStatus(
        HttpResponseMessage response, CacheEntry existing, CacheKey key, Func<RequestHeaders> getHeaders, bool useStale, Cancel cancel)
    {
        var status = response.GetCacheStatus(useStale, cache404, throwOnError);
        switch (status)
        {
            case CacheStatus.Hit:
            {
                using (response)
                {
                    store.RefreshExpiry(existing, response);
                    return (false, existing);
                }
            }
            case CacheStatus.UseStaleDueToError:
            {
                response.Dispose();
                return (false, existing);
            }
            case CacheStatus.Stored:
            case CacheStatus.Revalidate:
            {
                using (response)
                {
                    return (true, store.Replace(existing, response, key, getHeaders(), cancel));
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

    async Task<(bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response)> StoreNewResponseAsync(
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

    (bool revalidated, bool stored, CacheEntry? entry, HttpResponseMessage? response) StoreNewResponse(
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
