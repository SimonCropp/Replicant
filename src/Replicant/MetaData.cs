class MetaData(
    string? uri,
    List<KeyValuePair<string, List<string>>> responseHeaders,
    List<KeyValuePair<string, List<string>>> contentHeaders,
    List<KeyValuePair<string, List<string>>>? trailingHeaders = null,
    int? statusCode = null)
{
    public string? Uri { get; } = uri;
    public List<KeyValuePair<string, List<string>>> ResponseHeaders { get; } = responseHeaders;
    public List<KeyValuePair<string, List<string>>> ContentHeaders { get; } = contentHeaders;
    public List<KeyValuePair<string, List<string>>>? TrailingHeaders { get; } = trailingHeaders;
    public int? StatusCode { get; } = statusCode;

    public static MetaData FromEnumerables(
        string uri,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> responseHeaders,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> contentHeaders,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>>? trailingHeaders = null,
        HttpStatusCode? statusCode = null) =>
        new(uri, ToList(responseHeaders)!, ToList(contentHeaders)!, ToList(trailingHeaders),
            statusCode.HasValue ? (int) statusCode.Value : null);

    static List<KeyValuePair<string, List<string>>>? ToList(IEnumerable<KeyValuePair<string, IEnumerable<string>>>? input) =>
        input?
            .Select(_ => new KeyValuePair<string, List<string>>(_.Key, _.Value.ToList()))
            .ToList();

    // Every lookup reads the metadata. Sharing delete lets another process purge the entry at the same time.
    public static MetaData ReadMeta(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<MetaData>(stream)!;
    }

    public void ApplyToResponse(HttpResponseMessage response)
    {
        if (StatusCode.HasValue)
        {
            response.StatusCode = (HttpStatusCode) StatusCode.Value;
        }

        response.Headers.AddRange(ResponseHeaders);
        response.Content.Headers.AddRange(ContentHeaders);
#if NET8_0_OR_GREATER
        if (TrailingHeaders != null)
        {
            response.TrailingHeaders.AddRange(TrailingHeaders);
        }
#endif
    }
}
