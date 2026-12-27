// ReSharper disable ShortLivedHttpClient

public class QueryTests
{
    static HttpMethod query = new("QUERY");

    static string root = Path.Combine(Path.GetTempPath(), "ReplicantQueryTests");

    static string CachePath([CallerMemberName] string name = "") =>
        Path.Combine(root, name);

    [After(Class)]
    public static void Cleanup()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    static async Task QueryUsage(string cacheDirectory)
    {
        #region QueryUsage

        var handler = new ReplicantHandler(cacheDirectory)
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(
            new("QUERY"),
            "https://example.com/contacts")
        {
            Content = new StringContent(
                "select surname, givenname limit 10",
                Encoding.UTF8,
                "application/sql")
        };
        using var response = await client.SendAsync(request);

        #endregion
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SameQuery_IsServedFromCache(bool sync)
    {
        var server = new QueryServer();
        using var handler = new ReplicantHandler(CachePath($"SameQuery_{sync}"), server);
        using var client = new HttpClient(handler);

        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #1");
        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #1");

        await Assert.That(server.Received).HasSingleItem();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DifferentQueries_AreCachedSeparately(bool sync)
    {
        var server = new QueryServer();
        using var handler = new ReplicantHandler(CachePath($"DifferentQueries_{sync}"), server);
        using var client = new HttpClient(handler);

        HttpRequestMessage[] Build() =>
        [
            BuildQuery("a"),
            // content
            BuildQuery("b"),
            BuildQuery("A"),
            BuildQuery("a "),
            BuildQuery(""),
            // Content-Type
            BuildQuery("a", _ => _.ContentType = new("application/json")),
            BuildQuery("a", _ => _.ContentType = new("text/plain", "utf-16")),
            BuildQuery("a", _ => _.ContentType = null),
            // Content-Encoding
            BuildQuery("a", _ => _.ContentEncoding.Add("gzip")),
            // Content-Language
            BuildQuery("a", _ => _.ContentLanguage.Add("en")),
            BuildQuery("a", _ => _.ContentLanguage.Add("de")),
            // URL
            BuildQuery("a", uri: "http://example.com/other"),
            BuildQuery("a", uri: "http://example.com/query?a")
        ];

        var first = new List<string>();
        foreach (var request in Build())
        {
            first.Add(await Send(client, request, sync));
        }

        await Assert.That(server.Received.Count).IsEqualTo(first.Count);
        await Assert.That(first.Distinct().Count()).IsEqualTo(first.Count);

        // Each is then served from its own entry
        var second = new List<string>();
        foreach (var request in Build())
        {
            second.Add(await Send(client, request, sync));
        }

        await Assert.That(second).IsEquivalentTo(first, CollectionOrdering.Matching);
        await Assert.That(server.Received.Count).IsEqualTo(first.Count);
    }

    // The same characters split differently between the parts of the key
    [Test]
    public async Task KeyParts_AreSeparated()
    {
        HttpRequestMessage[] requests =
        [
            BuildQuery("", _ => Replace(_, "Content-Language", "ab")),
            BuildQuery("", _ => Replace(_, "Content-Language", "a", "b")),
            BuildQuery("b", _ => Replace(_, "Content-Language", "a")),
            BuildQuery("ab", _ => Replace(_, "Content-Language")),
            BuildQuery("", _ => Replace(_, "Content-Encoding", "ab")),
            BuildQuery("", _ => Replace(_, "Content-Type", "ab")),
            BuildQuery("b", _ => Replace(_, "Content-Type", "a")),
            BuildQuery("", _ => Replace(_, "Content-Type"), "http://example.com/queryab"),
            BuildQuery("b", _ => Replace(_, "Content-Type"), "http://example.com/querya")
        ];

        var hashes = new List<string>();
        foreach (var request in requests)
        {
            var key = await CacheKey.FromRequestAsync(request, default);
            await Assert.That(CacheKey.FromRequest(request, default).KeyHash).IsEqualTo(key.KeyHash);
            hashes.Add(key.KeyHash);
        }

        await Assert.That(hashes.Distinct().Count()).IsEqualTo(requests.Length);
    }

    static void Replace(HttpContentHeaders headers, string name, params string[] values)
    {
        headers.ContentType = null;
        if (values.Length > 0)
        {
            headers.TryAddWithoutValidation(name, values);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueryGetAndHead_AreCachedSeparately(bool sync)
    {
        var server = new QueryServer();
        using var handler = new ReplicantHandler(CachePath($"QueryGetAndHead_{sync}"), server);
        using var client = new HttpClient(handler);

        for (var i = 0; i < 2; i++)
        {
            // Without content, only the method tells them apart
            await Assert.That(await Send(client, new(query, uri), sync)).IsEqualTo("QUERY  #1");
            await Assert.That(await Send(client, new(HttpMethod.Get, uri), sync)).IsEqualTo("GET  #2");
            await Assert.That(await Send(client, new(HttpMethod.Head, uri), sync)).IsEqualTo("HEAD  #3");
        }

        await Assert.That(server.Received.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Expired_IsRevalidated(bool sync)
    {
        var path = CachePath($"Expired_{sync}");
        var server = new QueryServer
        {
            Etag = "\"v1\""
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #1");
        Expire(path);

        // The server answers 304
        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received)
            .IsEquivalentTo(new[] { "QUERY a", "QUERY a If-None-Match:\"v1\" If-Modified-Since" }, CollectionOrdering.Matching);

        // The 304 made the entry fresh again
        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received.Count).IsEqualTo(2);

        // Changed content replaces the entry
        Expire(path);
        server.Etag = "\"v2\"";
        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #3");
        await Assert.That(await Query(client, "a", sync)).IsEqualTo("QUERY a #3");
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Retry_ResendsContent(bool sync)
    {
        var path = CachePath($"Retry_{sync}");
        var server = new QueryServer
        {
            Failures = 2
        };
        using var handler = new ReplicantHandler(path, server, maxRetries: 2);
        using var client = new HttpClient(handler);

        // A stream that can only be read once
        HttpRequestMessage Build() =>
            new(query, uri)
            {
                Content = new StreamContent(new ReadOnceStream("streamed"))
            };

        await Assert.That(await Send(client, Build(), sync)).IsEqualTo("QUERY streamed #3");
        await Assert.That(await Send(client, Build(), sync)).IsEqualTo("QUERY streamed #3");

        await Assert.That(server.Received)
            .IsEquivalentTo(new[] { "QUERY streamed", "QUERY streamed", "QUERY streamed" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Error_IsReturnedAndNotCached()
    {
        var path = CachePath();
        var server = new QueryServer
        {
            Failures = 1
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        using var response = await client.SendAsync(BuildQuery("a"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(Directory.GetFiles(path)).IsEmpty();
    }

    [Test]
    public async Task StaleIfError_ReturnsStale()
    {
        var path = CachePath();
        var server = new QueryServer();
        using var handler = new ReplicantHandler(path, server, staleIfError: true);
        using var client = new HttpClient(handler);

        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        Expire(path);
        server.Failures = 1;

        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Cache404_IsCached()
    {
        var server = new QueryServer
        {
            Status = HttpStatusCode.NotFound
        };
        using var handler = new ReplicantHandler(CachePath(), server, cache404: true);
        using var client = new HttpClient(handler);

        for (var i = 0; i < 2; i++)
        {
            using var response = await client.SendAsync(BuildQuery("a"));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }

        await Assert.That(server.Received).HasSingleItem();
    }

    [Test]
    public async Task MinFreshness_SkipsRevalidation()
    {
        var path = CachePath();
        var server = new QueryServer();
        using var handler = new ReplicantHandler(path, server, minFreshness: TimeSpan.FromHours(1));
        using var client = new HttpClient(handler);

        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        Expire(path);

        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received).HasSingleItem();
    }

    [Test]
    public async Task AlwaysRevalidate_IgnoresFreshness()
    {
        var server = new QueryServer
        {
            Etag = "\"v1\""
        };
        using var handler = new ReplicantHandler(CachePath(), server, alwaysRevalidate: true);
        using var client = new HttpClient(handler);

        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        await Assert.That(await Query(client, "a")).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received.Count).IsEqualTo(2);
    }

    // Content that resumes on the captured context would deadlock if a sync send blocked that context
    [Test]
    public async Task Sync_DoesNotDeadlock()
    {
        var server = new QueryServer();
        using var handler = new ReplicantHandler(CachePath(), server);
        using var client = new HttpClient(handler);
        var status = new TaskCompletionSource<HttpStatusCode>();

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BlockedContext());
            using var request = new HttpRequestMessage(query, uri)
            {
                Content = new YieldingContent()
            };
            using var response = client.Send(request);
            status.SetResult(response.StatusCode);
        })
        {
            IsBackground = true
        };
        thread.Start();

        await Assert.That(await status.Task.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(server.Received.Single()).IsEqualTo("QUERY yielded");
    }

    static string uri = "http://example.com/query";

    static HttpRequestMessage BuildQuery(string content, Action<HttpContentHeaders>? modify = null, string? uri = null)
    {
        var request = new HttpRequestMessage(query, uri ?? QueryTests.uri)
        {
            Content = new StringContent(content)
        };
        modify?.Invoke(request.Content.Headers);
        return request;
    }

    static Task<string> Query(HttpClient client, string content, bool sync = false) =>
        Send(client, BuildQuery(content), sync);

    static async Task<string> Send(HttpClient client, HttpRequestMessage request, bool sync)
    {
        using (request)
        {
            using var response = sync
                ? client.Send(request)
                : await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
    }

    static void Expire(string path) =>
        File.SetLastWriteTimeUtc(Directory.GetFiles(path, "*.bin").Single(), DateTime.UtcNow.AddDays(-1));

    // Answers with the method and content it received, and how many requests it had received by then.
    // Reads the content the way HttpClientHandler does.
    class QueryServer :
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

    class ReadOnceStream(string content) :
        MemoryStream(Encoding.UTF8.GetBytes(content))
    {
        public override bool CanSeek => false;
    }

    class BlockedContext :
        SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
        }
    }

    class YieldingContent :
        HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await Task.Yield();
            stream.Write("yielded"u8);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
