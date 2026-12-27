// Identifies a cached response. The hash names the cache files, and the URI is recorded in the metadata.
readonly struct CacheKey
{
    // HttpMethod.Query only exists from net10
    static HttpMethod query = new("QUERY");

    // The request headers that say how to read the content, so the same bytes can be a different request
    static string[] contentHeaderNames = ["Content-Type", "Content-Encoding", "Content-Language"];

    public Uri Uri { get; }
    public string KeyHash { get; }

    // A HEAD response must not answer a GET. See CacheStore.IsHeadResponse
    public bool RejectsHeadResponse { get; }

    CacheKey(Uri uri, string keyHash, bool rejectsHeadResponse = false)
    {
        Uri = uri;
        KeyHash = keyHash;
        RejectsHeadResponse = rejectsHeadResponse;
    }

    // Only the URI is hashed. Caches already on disk are named this way, so it must not change.
    public static CacheKey ForGet(Uri uri) =>
        new(uri, Hash.Compute(uri.AbsoluteUri), rejectsHeadResponse: true);

    // An absolute URI cannot contain a space, so this never matches the key of a GET
    static CacheKey ForHead(Uri uri) =>
        new(uri, Hash.Compute($"HEAD {uri.AbsoluteUri}"));

    // For QUERY, and any other request with content. The content is part of the key
    // https://www.rfc-editor.org/rfc/rfc10008#section-2.7
    // It is hashed as is. Normalizing it could give two different requests the same key.
    // SHA256 rather than the SHA1 of the other keys, since content can come from anywhere. The longer
    // hash also means this never matches the key of a GET or HEAD without content.
    static CacheKey ForContent(HttpMethod method, Uri uri, HttpContentHeaders? headers, byte[] content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Describe(method, uri, headers));
        hash.AppendData(content);
        return new(uri, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    // BinaryWriter prefixes each string with its length, and each header has a count of its values,
    // so no two combinations of parts give the same bytes. The content follows, and needs no length since it is last.
    static byte[] Describe(HttpMethod method, Uri uri, HttpContentHeaders? headers)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(method.Method);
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

    // The methods that ReplicantHandler caches
    public static bool IsCacheable(HttpMethod method) =>
        method == HttpMethod.Get ||
        method == HttpMethod.Head ||
        method == query;

    // The uri is passed in since the URI of the request can differ from the one that was asked for.
    // ReadAsByteArrayAsync buffers the content, so it can still be sent, and sent again by a retry.
    public static async ValueTask<CacheKey> FromRequestAsync(HttpRequestMessage request, Uri uri, Cancel cancel)
    {
        var content = request.Content;
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (content == null)
        {
            return ForNoContent(request.Method, uri);
        }

        var bytes = await content.ReadAsByteArrayAsync(cancel);
        return ForContent(request.Method, uri, content.Headers, bytes);
    }

    // There is no public way to buffer content synchronously. Task.Run stops the content from
    // capturing the SynchronizationContext of this thread, which would deadlock since this thread blocks.
    public static CacheKey FromRequest(HttpRequestMessage request, Uri uri, Cancel cancel)
    {
        var content = request.Content;
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (content == null)
        {
            return ForNoContent(request.Method, uri);
        }

        var bytes = Task.Run(() => content.ReadAsByteArrayAsync(cancel), cancel).GetAwaiter().GetResult();
        return ForContent(request.Method, uri, content.Headers, bytes);
    }

    static CacheKey ForNoContent(HttpMethod method, Uri uri)
    {
        if (method == HttpMethod.Get)
        {
            return ForGet(uri);
        }

        if (method == HttpMethod.Head)
        {
            return ForHead(uri);
        }

        return ForContent(method, uri, null, []);
    }
}
