namespace Replicant;

/// <summary>
/// A <see cref="DelegatingHandler"/> that caches HTTP GET, HEAD and QUERY responses to disk.
/// Responses are cached per request content, so any request content is buffered in memory before it is sent.
/// Responses that have a Vary header are also cached per value of the request headers it names.
/// Non-success responses are returned to the caller (not thrown) and are not cached, unless 404 caching is enabled.
/// </summary>
public class ReplicantHandler : DelegatingHandler
{
    CacheSession session;
    bool ownsSession = true;

    /// <summary>
    /// Instantiate a new instance of <see cref="ReplicantHandler"/>.
    /// </summary>
    /// <param name="directory">The directory to store the cache files.</param>
    /// <param name="maxEntries">The maximum entries to store in the cache.</param>
    /// <param name="staleIfError">If true, return stale cached content when the server returns an error.</param>
    /// <param name="cache404">If true, cache 404 Not Found responses.</param>
    /// <param name="maxRetries">The maximum number of retries for transient HTTP failures. Default is 0 (no retries).</param>
    /// <param name="minFreshness">Minimum time a cached entry is considered fresh, overriding server cache headers.</param>
    /// <param name="alwaysRevalidate">If true, revalidate cached entries with the server on every use, ignoring freshness from cache headers and minFreshness. Useful for polling clients.</param>
    public ReplicantHandler(string directory, int maxEntries = 1000, bool staleIfError = false, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false) =>
        session = new(new(directory, maxEntries), staleIfError, cache404, maxRetries, minFreshness, alwaysRevalidate, throwOnError: false);

    /// <summary>
    /// Instantiate a new instance of <see cref="ReplicantHandler"/>.
    /// </summary>
    /// <param name="directory">The directory to store the cache files.</param>
    /// <param name="innerHandler">The inner <see cref="HttpMessageHandler"/>.</param>
    /// <param name="maxEntries">The maximum entries to store in the cache.</param>
    /// <param name="staleIfError">If true, return stale cached content when the server returns an error.</param>
    /// <param name="cache404">If true, cache 404 Not Found responses.</param>
    /// <param name="maxRetries">The maximum number of retries for transient HTTP failures. Default is 0 (no retries).</param>
    /// <param name="minFreshness">Minimum time a cached entry is considered fresh, overriding server cache headers.</param>
    /// <param name="alwaysRevalidate">If true, revalidate cached entries with the server on every use, ignoring freshness from cache headers and minFreshness. Useful for polling clients.</param>
    public ReplicantHandler(string directory, HttpMessageHandler innerHandler, int maxEntries = 1000, bool staleIfError = false, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false)
        : base(innerHandler) =>
        session = new(new(directory, maxEntries), staleIfError, cache404, maxRetries, minFreshness, alwaysRevalidate, throwOnError: false);

    /// <summary>
    /// Instantiate a new instance of <see cref="ReplicantHandler"/> using a shared <see cref="ReplicantCache"/>.
    /// The cache is not disposed when this handler is disposed.
    /// </summary>
    /// <param name="cache">The shared cache.</param>
    /// <param name="staleIfError">If true, return stale cached content when the server returns an error.</param>
    /// <param name="cache404">If true, cache 404 Not Found responses.</param>
    /// <param name="maxRetries">The maximum number of retries for transient HTTP failures. Default is 0 (no retries).</param>
    /// <param name="minFreshness">Minimum time a cached entry is considered fresh, overriding server cache headers.</param>
    /// <param name="alwaysRevalidate">If true, revalidate cached entries with the server on every use, ignoring freshness from cache headers and minFreshness. Useful for polling clients.</param>
    public ReplicantHandler(ReplicantCache cache, bool staleIfError = false, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false)
    {
        session = new(cache.Store, staleIfError, cache404, maxRetries, minFreshness, alwaysRevalidate, throwOnError: false);
        ownsSession = false;
    }

    /// <summary>
    /// Instantiate a new instance of <see cref="ReplicantHandler"/> using a shared <see cref="ReplicantCache"/>.
    /// The cache is not disposed when this handler is disposed.
    /// </summary>
    /// <param name="cache">The shared cache.</param>
    /// <param name="innerHandler">The inner <see cref="HttpMessageHandler"/>.</param>
    /// <param name="staleIfError">If true, return stale cached content when the server returns an error.</param>
    /// <param name="cache404">If true, cache 404 Not Found responses.</param>
    /// <param name="maxRetries">The maximum number of retries for transient HTTP failures. Default is 0 (no retries).</param>
    /// <param name="minFreshness">Minimum time a cached entry is considered fresh, overriding server cache headers.</param>
    /// <param name="alwaysRevalidate">If true, revalidate cached entries with the server on every use, ignoring freshness from cache headers and minFreshness. Useful for polling clients.</param>
    public ReplicantHandler(ReplicantCache cache, HttpMessageHandler innerHandler, bool staleIfError = false, bool cache404 = false, int maxRetries = 0, TimeSpan? minFreshness = null, bool alwaysRevalidate = false)
        : base(innerHandler)
    {
        session = new(cache.Store, staleIfError, cache404, maxRetries, minFreshness, alwaysRevalidate, throwOnError: false);
        ownsSession = false;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, Cancel cancel)
    {
        if (!CacheKey.IsCacheable(request.Method))
        {
            return base.SendAsync(request, cancel);
        }

        return SendAsyncCore(request, cancel);
    }

    async Task<HttpResponseMessage> SendAsyncCore(
        HttpRequestMessage request, Cancel cancel)
    {
        var key = await CacheKey.FromRequestAsync(request, request.RequestUri!, cancel);
        // Read now, since the conditional headers and the inner handlers change the request
        var headers = new RequestHeaders(request);
        var (_, _, resultFile, response) = await session.ProcessAsync(
            key,
            () => headers,
            possibleTimestamp =>
            {
                if (possibleTimestamp is { } timestamp)
                {
                    timestamp.ApplyHeadersToRequest(request);
                }

                return base.SendAsync(request, cancel);
            },
            cancel);

        return response ?? CacheStore.BuildResponseFromCache(resultFile!.Value);
    }

#if NET8_0_OR_GREATER

    protected override HttpResponseMessage Send(
        HttpRequestMessage request, Cancel cancel)
    {
        if (!CacheKey.IsCacheable(request.Method))
        {
            return base.Send(request, cancel);
        }

        return SendCore(request, cancel);
    }

    HttpResponseMessage SendCore(
        HttpRequestMessage request, Cancel cancel)
    {
        var key = CacheKey.FromRequest(request, request.RequestUri!, cancel);
        // Read now, since the conditional headers and the inner handlers change the request
        var headers = new RequestHeaders(request);
        var (_, _, resultFile, response) = session.Process(
            key,
            () => headers,
            timestamp =>
            {
                if (timestamp is { } t)
                {
                    t.ApplyHeadersToRequest(request);
                }

                return base.Send(request, cancel);
            },
            cancel);

        return response ?? CacheStore.BuildResponseFromCache(resultFile!.Value);
    }

#endif

    /// <summary>
    /// Purge all cached items.
    /// </summary>
    public void Purge() => session.Purge();

    /// <summary>
    /// Purge cached items that exceed max entries, ordered by last access time.
    /// </summary>
    public void PurgeOld() => session.PurgeOld();

    protected override void Dispose(bool disposing)
    {
        if (disposing && ownsSession)
        {
            session.Dispose();
        }

        base.Dispose(disposing);
    }
}
