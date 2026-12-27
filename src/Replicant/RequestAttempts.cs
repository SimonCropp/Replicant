// The requests for one use of HttpCache. The first is built before the cache is read, since it decides which
// entry is used, and is then the one sent. A request can only be sent once, so each retry needs another.
class RequestAttempts(Uri uri, Action<HttpRequestMessage>? modifyRequest, Func<HttpClient> getClient) :
    IDisposable
{
    bool sent;
    HttpClient? client;
    RequestHeaders? headers;

    public HttpRequestMessage Request { get; private set; } = Build(uri, modifyRequest);

    // Each attempt gets its client once, and only if it is needed: a clientFunc can be expensive
    public HttpClient Client => client ??= getClient();

    // Of the last request sent, or of the first if none is sent yet
    public RequestHeaders Headers => headers ??= new(Request, Client);

    public void PrepareToSend(Timestamp? timestamp)
    {
        if (sent)
        {
            Request.Dispose();
            Request = Build(uri, modifyRequest);
            client = null;
            headers = null;
        }

        sent = true;

        // Read before the conditional headers are added
        _ = Headers;
        timestamp?.ApplyHeadersToRequest(Request);
    }

    static HttpRequestMessage Build(Uri uri, Action<HttpRequestMessage>? modifyRequest)
    {
        HttpRequestMessage request = new(HttpMethod.Get, uri);
        modifyRequest?.Invoke(request);
        return request;
    }

    public void Dispose() =>
        Request.Dispose();
}
