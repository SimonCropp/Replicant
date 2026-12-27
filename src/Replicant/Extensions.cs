static class Extensions
{
    public static void CopyTo(this HttpContent content, Stream target, Cancel cancel) =>
        content.CopyTo(target, null, cancel);

    public static HttpResponseMessage SendEx(
        this HttpClient client,
        HttpRequestMessage request,
        Cancel cancel)
    {
        try
        {
            return client.Send(request, cancel);
        }
        catch (HttpRequestException exception)
        {
            throw BuildHttpException(request, exception);
        }
    }

    public static DateTimeOffset GetLastModified(this HttpResponseMessage response, DateTimeOffset now)
    {
        var contentHeaders = response.Content.Headers;
        if (contentHeaders.LastModified == null)
        {
            return now;
        }

        return contentHeaders.LastModified.Value;
    }

    public static bool IsNoCache(this HttpResponseMessage response)
    {
        var cacheControl = response.Headers.CacheControl;
        return cacheControl is {NoCache: true};
    }

    public static bool IsNoStore(this HttpResponseMessage response)
    {
        var cacheControl = response.Headers.CacheControl;
        return cacheControl is {NoStore: true};
    }

    // A stored response with "Vary: *" can only be used once the server confirms it. That takes an ETag,
    // since another response for the same URI can have the same Last-Modified.
    public static bool IsNotStorable(this HttpResponseMessage response) =>
        response.IsNoStore() ||
        (Vary.FromResponse(response).IsAny &&
         Etag.FromResponse(response).IsEmpty);

    public static bool IsNotModified(this HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.NotModified;

    public static void EnsureSuccess(this HttpResponseMessage response)
    {
        try
        {
            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException exception)
        {
            throw BuildHttpException(response, exception);
        }
    }

    static HttpRequestException BuildHttpException(HttpResponseMessage response, HttpRequestException exception)
    {
        var uri = response.RequestMessage?.RequestUri?.OriginalString;
        var message = $"{exception.Message} Uri: {uri}";
#if NET8_0_OR_GREATER
        return new(message, exception.InnerException, exception.StatusCode);
#else
        return new(message, exception.InnerException);
#endif
    }

    static HttpRequestException BuildHttpException(HttpRequestMessage request, HttpRequestException exception)
    {
        var uri = request.RequestUri?.OriginalString;
        var message = $"{exception.Message} Uri: {uri}";
#if NET8_0_OR_GREATER
        return new(message, exception.InnerException, exception.StatusCode);
#else
        return new(message, exception.InnerException);
#endif
    }

    public static async Task<HttpResponseMessage> SendAsyncEx(
        this HttpClient client,
        HttpRequestMessage request,
        Cancel cancel)
    {
        try
        {
            return await client.SendAsync(request, cancel);
        }
        catch (HttpRequestException exception)
        {
            throw BuildHttpException(request, exception);
        }
    }

    public static IEnumerable<KeyValuePair<string, IEnumerable<string>>> TrailingHeaders(this HttpResponseMessage response) =>
#if NET8_0_OR_GREATER
        response.TrailingHeaders;
#else
        [];
#endif

    static TimeSpan maxHeuristicFreshness = TimeSpan.FromDays(1);

    /// <summary>
    /// Null means there is no expiry information, so the entry is revalidated on every use.
    /// </summary>
    public static DateTimeOffset? GetExpiry(this HttpResponseMessage response, DateTimeOffset now)
    {
        var responseHeaders = response.Headers;
        var contentHeaders = response.Content.Headers;
        var cacheControl = responseHeaders.CacheControl;

        // no-cache: revalidate before every use
        if (cacheControl is {NoCache: true})
        {
            return DateTimeOffset.MinValue;
        }

        // max-age takes precedence over Expires https://www.rfc-editor.org/rfc/rfc9111#name-calculating-freshness-lifet
        if (cacheControl?.MaxAge != null)
        {
            return now.Add(cacheControl.MaxAge.Value);
        }

        // An invalid Expires (e.g. "-1" or "0") is returned as MinValue, which means already expired
        if (contentHeaders.Expires != null)
        {
            return contentHeaders.Expires.Value;
        }

        // Heuristic freshness https://www.rfc-editor.org/rfc/rfc9111#heuristic.freshness
        // 10% of the time since Last-Modified, capped at one day
        var lastModified = contentHeaders.LastModified;
        if (lastModified != null &&
            lastModified < now)
        {
            var age = TimeSpan.FromTicks((now - lastModified.Value).Ticks / 10);
            if (age > maxHeuristicFreshness)
            {
                age = maxHeuristicFreshness;
            }

            return now.Add(age);
        }

        return null;
    }

    public static void AddIfNoneMatch(this HttpRequestMessage request, Etag etag)
    {
        if (!etag.IsEmpty)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag.ForWeb);
        }
    }

    public static void AddRange(this HttpHeaders to, List<KeyValuePair<string, List<string>>> from)
    {
        foreach (var keyValue in from)
        {
            to.TryAddWithoutValidation(keyValue.Key, keyValue.Value);
        }
    }
}