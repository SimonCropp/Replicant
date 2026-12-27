// Answers with the method and content it received, and how many requests it had received by then.
// Reads the content the way HttpClientHandler does.
class EchoServer :
    HttpMessageHandler
{
    public string? Etag { get; set; }
    public int Failures { get; set; }
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public List<string> Received { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel)
    {
        using var stream = new MemoryStream();
        if (request.Content != null)
        {
            await request.Content.CopyToAsync(stream, cancel);
        }

        return Respond(request, stream);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel)
    {
        using var stream = new MemoryStream();
        request.Content?.CopyTo(stream, null, cancel);
        return Respond(request, stream);
    }

    HttpResponseMessage Respond(HttpRequestMessage request, MemoryStream stream)
    {
        var received = $"{request.Method} {Encoding.UTF8.GetString(stream.ToArray())}";
        var ifNoneMatch = request.Headers.IfNoneMatch.SingleOrDefault()?.Tag;
        var description = received;
        if (ifNoneMatch != null)
        {
            description += $" If-None-Match:{ifNoneMatch}";
        }

        if (request.Headers.IfModifiedSince != null)
        {
            description += " If-Modified-Since";
        }

        Received.Add(description);

        if (Failures > 0)
        {
            Failures--;
            return new(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("error")
            };
        }

        var notModified = Etag != null && ifNoneMatch == Etag;
        var response = new HttpResponseMessage(notModified ? HttpStatusCode.NotModified : Status)
        {
            Content = new StringContent(notModified ? "" : $"{received} #{Received.Count}"),
            Headers =
            {
                CacheControl = CacheHeaders.OneDay
            }
        };
        if (Etag != null)
        {
            response.Headers.ETag = new(Etag);
        }

        return response;
    }
}
