// Identifies a cached response. The hash names the cache files, and the URI is recorded in the metadata.
readonly struct CacheKey
{
    // HttpMethod.Query only exists from net10
    static HttpMethod query = new("QUERY");

    // The request headers that say how to read the content, so the same bytes can be a different query
    static string[] contentHeaderNames = ["Content-Type", "Content-Encoding", "Content-Language"];

    public Uri Uri { get; }
    public string KeyHash { get; }

    // True when the request is known to be a GET, so a stored HEAD response must not answer it.
    // See CacheStore.IsHeadResponse
    public bool RejectsHeadResponse { get; }

    CacheKey(Uri uri, string keyHash, bool rejectsHeadResponse)
    {
        Uri = uri;
        KeyHash = keyHash;
        RejectsHeadResponse = rejectsHeadResponse;
    }

    // Only the URI is hashed. Caches already on disk are named this way, so it must not change.
    public static CacheKey ForGet(Uri uri, bool rejectsHeadResponse = true) =>
        new(uri, Hash.Compute(uri.AbsoluteUri), rejectsHeadResponse);

    // An absolute URI cannot contain a space, so this never matches the key of a GET
    public static CacheKey ForHead(Uri uri) =>
        new(uri, Hash.Compute($"HEAD {uri.AbsoluteUri}"), false);

    // The content is part of the key https://www.rfc-editor.org/rfc/rfc10008#section-2.7
    // It is hashed as is. Normalizing it could give two different queries the same key.
    // SHA256 rather than the SHA1 of the other keys, since content can come from anywhere. The longer
    // hash also means this never matches the key of a GET or HEAD.
    static CacheKey ForQuery(Uri uri, HttpContentHeaders? headers, byte[] content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(DescribeQuery(uri, headers));
        hash.AppendData(content);
        return new(uri, Convert.ToHexStringLower(hash.GetHashAndReset()), false);
    }

    // BinaryWriter prefixes each string with its length, and each header has a count of its values,
    // so no two combinations of parts give the same bytes. The content follows, and needs no length since it is last.
    static byte[] DescribeQuery(Uri uri, HttpContentHeaders? headers)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(query.Method);
        writer.Write(uri.AbsoluteUri);
        foreach (var name in contentHeaderNames)
        {
            string[] values = [];
            if (headers != null &&
                headers.TryGetValues(name, out var found))
            {
                values = found.ToArray();
            }

            writer.Write(values.Length);
            foreach (var value in values)
            {
                writer.Write(value);
            }
        }

        writer.Flush();
        return stream.ToArray();
    }

    public static bool IsCacheable(HttpMethod method) =>
        method == HttpMethod.Get ||
        method == HttpMethod.Head ||
        method == query;

    // ReadAsByteArrayAsync buffers the content, so it can still be sent, and sent again by a retry
    public static async ValueTask<CacheKey> FromRequestAsync(HttpRequestMessage request, Cancel cancel)
    {
        if (request.Method != query)
        {
            return FromGetOrHead(request);
        }

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        var content = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancel);
        return ForQuery(request.RequestUri!, request.Content?.Headers, content);
    }

#if NET8_0_OR_GREATER

    // There is no public way to buffer content synchronously. Task.Run stops the content from
    // capturing the SynchronizationContext of this thread, which would deadlock since this thread blocks.
    public static CacheKey FromRequest(HttpRequestMessage request, Cancel cancel)
    {
        if (request.Method != query)
        {
            return FromGetOrHead(request);
        }

        var requestContent = request.Content;
        var content = requestContent == null
            ? []
            : Task.Run(() => requestContent.ReadAsByteArrayAsync(cancel), cancel).GetAwaiter().GetResult();
        return ForQuery(request.RequestUri!, requestContent?.Headers, content);
    }

#endif

    static CacheKey FromGetOrHead(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (request.Method == HttpMethod.Head)
        {
            return ForHead(uri);
        }

        return ForGet(uri);
    }
}
