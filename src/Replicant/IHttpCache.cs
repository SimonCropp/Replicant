namespace Replicant;

/// <summary>
/// Downloads resources, and caches the responses to disk.
/// </summary>
/// <remarks>
/// Members that take a <c>modifyRequest</c> run it on every call, including when the response comes from the cache,
/// and again for each retry. The method and the content it sets are part of the cache key. A request header it sets
/// matters only when the Vary header of the cached response names it.
/// The request and its content are disposed after use, so it must create new content each time it runs.
/// An item that is added manually is used for every GET of its URI, even if the response has a Vary header.
/// </remarks>
public interface IHttpCache:
    IDisposable,
    IAsyncDisposable
{
    /// <summary>
    /// Download a resource and store the result in <paramref name="path"/>.
    /// </summary>
    Task ToFileAsync(
        string uri,
        string path,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="path"/>.
    /// </summary>
    Task ToFileAsync(
        Uri uri,
        string path,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="path"/>.
    /// </summary>
    void ToFile(
        string uri,
        string path,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="path"/>.
    /// </summary>
    void ToFile(
        Uri uri,
        string path,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    void AddItem(string uri, HttpResponseMessage response, Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    void AddItem(Uri uri, HttpResponseMessage response, Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    Task AddItemAsync
    (string uri,
        HttpResponseMessage response,
        Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    Task AddItemAsync(
        Uri uri,
        HttpResponseMessage response,
        Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    Task AddItemAsync(
        string uri,
        Stream stream,
        DateTimeOffset? expiry = null,
        DateTimeOffset? modified = null,
        string? etag = null,
        Headers? responseHeaders = null,
        Headers? contentHeaders = null,
        Headers? trailingHeaders = null,
        Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    Task AddItemAsync(
        string uri,
        string content,
        DateTimeOffset? expiry = null,
        DateTimeOffset? modified = null,
        string? etag = null,
        Headers? responseHeaders = null,
        Headers? contentHeaders = null,
        Headers? trailingHeaders = null,
        Cancel cancel = default);

    /// <summary>
    /// Manually add an item to the cache.
    /// </summary>
    Task AddItemAsync(
        Uri uri,
        Stream stream,
        DateTimeOffset? expiry = null,
        DateTimeOffset? modified = null,
        string? etag = null,
        Headers? responseHeaders = null,
        Headers? contentHeaders = null,
        Headers? trailingHeaders = null,
        Cancel cancel = default);

    /// <summary>
    /// Purge all items from the cache.
    /// </summary>
    void Purge();

    /// <summary>
    /// Purge old items based on maxEntries.
    /// </summary>
    void PurgeOld();

    /// <summary>
    /// Download a resource and return the result as <see cref="System.IO.Stream"/>.
    /// </summary>
    Task<Stream> StreamAsync(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="System.IO.Stream"/>.
    /// </summary>
    Task<Stream> StreamAsync(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="System.IO.Stream"/>.
    /// </summary>
    Stream Stream(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="System.IO.Stream"/>.
    /// </summary>
    Stream Stream(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="stream"/>.
    /// </summary>
    Task ToStreamAsync(
        string uri,
        Stream stream,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="stream"/>.
    /// </summary>
    Task ToStreamAsync(
        Uri uri,
        Stream stream,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="stream"/>.
    /// </summary>
    void ToStream(
        string uri,
        Stream stream,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and store the result in <paramref name="stream"/>.
    /// </summary>
    void ToStream(
        Uri uri,
        Stream stream,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a string.
    /// </summary>
    Task<string> StringAsync(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a string.
    /// </summary>
    Task<string> StringAsync(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a string.
    /// </summary>
    string String(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a string.
    /// </summary>
    string String(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    IAsyncEnumerable<string> LinesAsync(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    IAsyncEnumerable<string> LinesAsync(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    IEnumerable<string> Lines(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    IEnumerable<string> Lines(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="HttpResponseMessage"/>.
    /// </summary>
    Task<HttpResponseMessage> ResponseAsync(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="HttpResponseMessage"/>.
    /// </summary>
    Task<HttpResponseMessage> ResponseAsync(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="HttpResponseMessage"/>.
    /// </summary>
    Task<HttpResponseMessage> Response(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as <see cref="HttpResponseMessage"/>.
    /// </summary>
    Task<HttpResponseMessage> Response(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as byte array.
    /// </summary>
    Task<byte[]> BytesAsync(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as byte array.
    /// </summary>
    Task<byte[]> BytesAsync(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a byte array.
    /// </summary>
    byte[] Bytes(
        string uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);

    /// <summary>
    /// Download a resource and return the result as a byte array.
    /// </summary>
    byte[] Bytes(
        Uri uri,
        bool staleIfError = false,
        Action<HttpRequestMessage>? modifyRequest = null,

        Cancel cancel = default);
}