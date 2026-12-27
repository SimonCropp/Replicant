// ReSharper disable ShortLivedHttpClient

public class ModifyRequestTests
{
    static string uri = "http://example.com/modify-request";

    static string root = Path.Combine(Path.GetTempPath(), "ReplicantModifyRequestTests");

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

    static Action<HttpRequestMessage> Modify(string method, string? content = null, string mediaType = "text/plain") =>
        _ =>
        {
            _.Method = new(method);
            if (content != null)
            {
                _.Content = new StringContent(content, Encoding.UTF8, mediaType);
            }
        };

    static async Task<string> Get(HttpCache cache, Action<HttpRequestMessage>? modifyRequest, bool sync) =>
        sync
            ? cache.String(uri, modifyRequest: modifyRequest)
            : await cache.StringAsync(uri, modifyRequest: modifyRequest);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MethodAndContent_AreCachedSeparately(bool sync)
    {
        var server = new EchoServer();
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(CachePath($"MethodAndContent_{sync}"), client);

        Action<HttpRequestMessage>?[] modifications =
        [
            null,
            Modify("HEAD"),
            Modify("QUERY", "a"),
            Modify("QUERY", "b"),
            Modify("QUERY", "a", "application/json"),
            Modify("POST"),
            Modify("POST", "a"),
            Modify("POST", "b"),
            Modify("GET", "a"),
            Modify("GET", "b")
        ];

        var first = new List<string>();
        foreach (var modification in modifications)
        {
            first.Add(await Get(cache, modification, sync));
        }

        await Assert.That(first)
            .IsEquivalentTo(
                new[]
                {
                    "GET  #1",
                    "HEAD  #2",
                    "QUERY a #3",
                    "QUERY b #4",
                    "QUERY a #5",
                    "POST  #6",
                    "POST a #7",
                    "POST b #8",
                    "GET a #9",
                    "GET b #10"
                },
                CollectionOrdering.Matching);

        // Each is then served from its own entry
        var second = new List<string>();
        foreach (var modification in modifications)
        {
            second.Add(await Get(cache, modification, sync));
        }

        await Assert.That(second).IsEquivalentTo(first, CollectionOrdering.Matching);
        await Assert.That(server.Received.Count).IsEqualTo(modifications.Length);
    }

    // Only the method and content are part of the key, so an entry already on disk is still found
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnlyHeadersModified_UsesTheEntryOfAPlainGet(bool sync)
    {
        var server = new EchoServer();
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(CachePath($"OnlyHeaders_{sync}"), client);

        await cache.AddItemAsync(uri, "added", expiry: DateTimeOffset.UtcNow.AddDays(1));

        await Assert.That(await Get(cache, _ => _.Headers.Add("Key", "Value"), sync)).IsEqualTo("added");
        await Assert.That(server.Received).IsEmpty();
    }

    [Test]
    [Arguments("GET", null)]
    [Arguments("GET", "a")]
    [Arguments("HEAD", null)]
    [Arguments("QUERY", "a")]
    public async Task SameKeyAsHandler(string method, string? content)
    {
        var path = CachePath($"SameKeyAsHandler_{method}_{content}");
        var server = new EchoServer();

        string stored;
        using (var handler = new ReplicantHandler(path, server))
        using (var handlerClient = new HttpClient(handler, disposeHandler: false))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            Modify(method, content)(request);
            using var response = await handlerClient.SendAsync(request);
            stored = await response.Content.ReadAsStringAsync();
        }

        using var client = new HttpClient(new EchoServer
        {
            Status = HttpStatusCode.InternalServerError
        });
        await using var cache = new HttpCache(path, client);
        await Assert.That(await cache.StringAsync(uri, modifyRequest: Modify(method, content))).IsEqualTo(stored);
    }

    // Some servers (e.g. Elasticsearch) take a GET with content
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Handler_GetWithContent_IsCachedPerContent(bool sync)
    {
        var server = new EchoServer();
        using var handler = new ReplicantHandler(CachePath($"HandlerGetWithContent_{sync}"), server);
        using var client = new HttpClient(handler);

        async Task<string> Send(string? content)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            Modify("GET", content)(request);
            using var response = sync
                ? client.Send(request)
                : await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }

        for (var i = 0; i < 2; i++)
        {
            await Assert.That(await Send(null)).IsEqualTo("GET  #1");
            await Assert.That(await Send("a")).IsEqualTo("GET a #2");
            await Assert.That(await Send("b")).IsEqualTo("GET b #3");
        }

        await Assert.That(server.Received.Count).IsEqualTo(3);
    }

    // It runs before the cache is read, since it decides which entry to read. The request it
    // modified is then the one sent, and each retry needs another since a request can only be sent once.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RunsOncePerUseAndOncePerRetry(bool sync)
    {
        var server = new EchoServer
        {
            Failures = 1
        };
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(CachePath($"RunsOnce_{sync}"), client, maxRetries: 1);

        var count = 0;

        void ModifyRequest(HttpRequestMessage request)
        {
            count++;
            Modify("QUERY", "a")(request);
        }

        // The first attempt fails, and the retry succeeds
        await Assert.That(await Get(cache, ModifyRequest, sync)).IsEqualTo("QUERY a #2");
        await Assert.That(count).IsEqualTo(2);

        // Served from cache
        await Assert.That(await Get(cache, ModifyRequest, sync)).IsEqualTo("QUERY a #2");
        await Assert.That(count).IsEqualTo(3);
        await Assert.That(server.Received.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Expired_IsRevalidated(bool sync)
    {
        var path = CachePath($"Expired_{sync}");
        var server = new EchoServer
        {
            Etag = "\"v1\""
        };
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(path, client);

        await Assert.That(await Get(cache, Modify("QUERY", "a"), sync)).IsEqualTo("QUERY a #1");
        File.SetLastWriteTimeUtc(Directory.GetFiles(path, "*.bin").Single(), DateTime.UtcNow.AddDays(-1));

        await Assert.That(await Get(cache, Modify("QUERY", "a"), sync)).IsEqualTo("QUERY a #1");
        await Assert.That(server.Received)
            .IsEquivalentTo(new[] { "QUERY a", "QUERY a If-None-Match:\"v1\" If-Modified-Since" }, CollectionOrdering.Matching);
    }
}
