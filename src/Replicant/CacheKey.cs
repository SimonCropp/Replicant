// Identifies a cached response. The hash names the cache files, and the URI is recorded in the metadata.
readonly struct CacheKey
{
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

    public static bool IsCacheable(HttpMethod method) =>
        method == HttpMethod.Get ||
        method == HttpMethod.Head;

    public static CacheKey FromRequest(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (request.Method == HttpMethod.Head)
        {
            return ForHead(uri);
        }

        return ForGet(uri);
    }
}
