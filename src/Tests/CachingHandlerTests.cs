// ReSharper disable ShortLivedHttpClient
// ReSharper disable UnusedVariable

using Microsoft.Extensions.DependencyInjection;

public class CachingHandlerTests
{
    static string root = Path.Combine(Path.GetTempPath(), "ReplicantHandlerTests");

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

    static async Task ReplicantHandlerUsage(string cacheDirectory)
    {
        #region ReplicantHandlerUsage

        var handler = new ReplicantHandler(cacheDirectory)
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(handler);
        var response = await client.GetAsync("https://example.com");

        #endregion
    }

    static void HttpClientFactoryUsage(string cacheDirectory)
    {
        #region HttpClientFactoryUsage

        var services = new ServiceCollection();
        services.AddHttpClient("CachedClient")
            .AddHttpMessageHandler(() => new ReplicantHandler(cacheDirectory));

        #endregion
    }

    static void HttpClientFactorySharedCacheUsage(string cacheDirectory)
    {
        #region HttpClientFactorySharedCacheUsage

        var services = new ServiceCollection();
        services.AddReplicantCache(cacheDirectory);
        services.AddHttpClient("CachedClient")
            .AddReplicantCaching();

        #endregion
    }

    [Test]
    public async Task BasicCaching()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("hello"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        var content1 = await client.GetStringAsync("http://example.com/test");
        await Assert.That(content1).IsEqualTo("hello");

        // Second request served from cache (mock has no more responses)
        var content2 = await client.GetStringAsync("http://example.com/test");
        await Assert.That(content2).IsEqualTo("hello");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);
    }

    [Test]
    public async Task HeadRequest()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(""),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        using var request1 = new HttpRequestMessage(HttpMethod.Head, "http://example.com/head");
        using var response1 = await client.SendAsync(request1);
        await Assert.That(response1.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // Second HEAD served from cache
        using var request2 = new HttpRequestMessage(HttpMethod.Head, "http://example.com/head");
        using var response2 = await client.SendAsync(request2);
        await Assert.That(response2.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // Answers a GET with content, and a HEAD with the same headers but no content
    class HeadServer(string content) :
        HttpMessageHandler
    {
        public List<HttpMethod> Received { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel) =>
            Task.FromResult(Respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel) =>
            Respond(request);

        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Received.Add(request.Method);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.Method == HttpMethod.Head ? "" : content),
                Headers =
                {
                    CacheControl = CacheHeaders.OneDay
                }
            };
            response.Content.Headers.ContentLength = content.Length;
            return response;
        }
    }

    static async Task<string> Send(HttpClient client, HttpMethod method, string uri, bool sync)
    {
        using var request = new HttpRequestMessage(method, uri);
        using var response = sync
            ? client.Send(request)
            : await client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeadThenGet_AreCachedSeparately(bool sync)
    {
        var path = CachePath($"HeadThenGet_{sync}");
        var server = new HeadServer("hello");
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/head-then-get";

        await Assert.That(await Send(client, HttpMethod.Head, uri, sync)).IsEqualTo("");
        await Assert.That(await Send(client, HttpMethod.Get, uri, sync)).IsEqualTo("hello");

        // Each is then served from its own entry
        await Assert.That(await Send(client, HttpMethod.Head, uri, sync)).IsEqualTo("");
        await Assert.That(await Send(client, HttpMethod.Get, uri, sync)).IsEqualTo("hello");

        await Assert.That(server.Received)
            .IsEquivalentTo(new[] { HttpMethod.Head, HttpMethod.Get }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetThenHead_KeepsGetEntry(bool sync)
    {
        var path = CachePath($"GetThenHead_{sync}");
        var server = new HeadServer("hello");
        // Revalidate every use, so the HEAD response is stored after the GET response
        using var handler = new ReplicantHandler(path, server, alwaysRevalidate: true);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/get-then-head";

        await Assert.That(await Send(client, HttpMethod.Get, uri, sync)).IsEqualTo("hello");
        await Assert.That(await Send(client, HttpMethod.Head, uri, sync)).IsEqualTo("");

        // Storing the HEAD response must not have replaced the GET entry
        var getEntry = Directory
            .GetFiles(path, $"{Hash.Compute(uri)}_*.bin")
            .Single();
        await Assert.That(await File.ReadAllTextAsync(getEntry)).IsEqualTo("hello");
    }

    // Before HEAD had its own cache key, a HEAD response was stored where a GET finds it
    static async Task WriteEntry(string path, string uri, string content, string contentLength)
    {
        Directory.CreateDirectory(path);
        var pair = FilePair.FromContentFile(
            Path.Combine(path, $"{Hash.Compute(uri)}_2026-01-01T000000_Sv1.bin"));
        await File.WriteAllTextAsync(pair.Content, content);
        var meta = MetaData.FromEnumerables(
            uri,
            [],
            [new("Content-Length", [contentLength])],
            [],
            HttpStatusCode.OK);
        await File.WriteAllTextAsync(pair.Meta, System.Text.Json.JsonSerializer.Serialize(meta));
        pair.SetExpiry(DateTimeOffset.UtcNow.AddDays(1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeadResponseStoredByOldVersion_IsNotServedToGet(bool sync)
    {
        var path = CachePath($"OldHead_{sync}");
        var uri = "http://example.com/old-head";
        await WriteEntry(path, uri, content: "", contentLength: "5");
        var server = new HeadServer("hello");
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await Send(client, HttpMethod.Get, uri, sync)).IsEqualTo("hello");
        await Assert.That(await Send(client, HttpMethod.Get, uri, sync)).IsEqualTo("hello");

        await Assert.That(server.Received).HasSingleItem();
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();
    }

    [Test]
    public async Task EmptyGetResponseStoredByOldVersion_IsServed()
    {
        var path = CachePath();
        var uri = "http://example.com/old-empty-get";
        await WriteEntry(path, uri, content: "", contentLength: "0");
        var server = new HeadServer("hello");
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("");
        await Assert.That(server.Received).IsEmpty();
    }

    [Test]
    public async Task HeadResponseStoredByOldVersion_HttpCache_IsNotServedToGet()
    {
        var path = CachePath();
        var uri = "http://example.com/old-head-http-cache";
        await WriteEntry(path, uri, content: "", contentLength: "5");
        var server = new HeadServer("hello");
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(path, client);

        await Assert.That(await cache.StringAsync(uri)).IsEqualTo("hello");
        await Assert.That(server.Received).HasSingleItem();
    }

    // modifyRequest can make the request a HEAD, and then the stored HEAD response is the right answer
    [Test]
    public async Task HeadViaModifyRequest_HttpCache_IsServedFromCache()
    {
        var path = CachePath();
        var uri = "http://example.com/head-modify-request";
        var server = new HeadServer("hello");
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(path, client);

        for (var i = 0; i < 2; i++)
        {
            using var response = await cache.ResponseAsync(uri, modifyRequest: _ => _.Method = HttpMethod.Head);
            await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(5);
        }

        await Assert.That(server.Received).HasSingleItem();
    }

    [Test]
    public async Task CacheHit_NotModified()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("original content")
            },
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent("")
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        // First request: stored
        var content1 = await client.GetStringAsync("http://example.com/revalidate");
        await Assert.That(content1).IsEqualTo("original content");

        // Expire the cached file
        var binFile = Directory.GetFiles(path, "*.bin").Single();
        File.SetLastWriteTimeUtc(binFile, new(2020, 1, 1));

        // Second request: revalidation returns 304, cached content served
        var content2 = await client.GetStringAsync("http://example.com/revalidate");
        await Assert.That(content2).IsEqualTo("original content");
    }

    // Answers 304 when If-None-Match matches its current ETag, otherwise 200 with content
    // that expires at once, so every request revalidates.
    class EtagServer : HttpMessageHandler
    {
        public string Etag = "\"v1\"";
        public List<string?> IfNoneMatchSent = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel)
        {
            var ifNoneMatch = request.Headers.IfNoneMatch.SingleOrDefault()?.Tag;
            IfNoneMatchSent.Add(ifNoneMatch);
            if (ifNoneMatch == Etag)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Content = new StringContent("")
                });
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"content {Etag}")
            };
            response.Headers.ETag = EntityTagHeaderValue.Parse(Etag);
            response.Headers.CacheControl = new()
            {
                MaxAge = TimeSpan.Zero
            };
            return Task.FromResult(response);
        }
    }

    [Test]
    public async Task ContentChange_RevalidatesWithNewestCopy()
    {
        var path = CachePath();
        var server = new EtagServer();
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/changing";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content \"v1\"");

        server.Etag = "\"v2\"";
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content \"v2\"");

        // The v2 copy replaces the v1 copy, rather than sitting beside it
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();

        // Later requests revalidate the v2 copy, so the server answers 304 instead of resending
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content \"v2\"");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content \"v2\"");

        await Assert.That(server.IfNoneMatchSent)
            .IsEquivalentTo(new[] { null, "\"v1\"", "\"v2\"", "\"v2\"" }, CollectionOrdering.Matching);
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();
    }

    [Test]
    public async Task NoStore()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("no-store content"),
                Headers =
                {
                    CacheControl = new()
                    {
                        NoStore = true
                    }
                }
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        var content = await client.GetStringAsync("http://example.com/nostore");
        await Assert.That(content).IsEqualTo("no-store content");

        // No files should be cached
        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(0);
    }

    [Test]
    public async Task StaleIfError()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached content"),
            },
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("error")
            });
        using var handler = new ReplicantHandler(path, inner, staleIfError: true);
        using var client = new HttpClient(handler);

        // First request: stored
        var content1 = await client.GetStringAsync("http://example.com/stale");
        await Assert.That(content1).IsEqualTo("cached content");

        // Expire the cached file
        var binFile = Directory.GetFiles(path, "*.bin").Single();
        File.SetLastWriteTimeUtc(binFile, new(2020, 1, 1));

        // Second request: server error, stale content returned
        var content2 = await client.GetStringAsync("http://example.com/stale");
        await Assert.That(content2).IsEqualTo("cached content");
    }

    [Test]
    public async Task NonGetPostPassthrough()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("post response")
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        var response = await client.PostAsync(
            "http://example.com/post",
            new StringContent("body"));
        var content = await response.Content.ReadAsStringAsync();
        await Assert.That(content).IsEqualTo("post response");

        // POST should not be cached
        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Purge()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("to purge")
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        await client.GetStringAsync("http://example.com/purge");
        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);

        handler.Purge();

        binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(0);
    }

    [Test]
    public async Task NoCache_StoresButRevalidates()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("content"),
                Headers =
                {
                    CacheControl = new()
                    {
                        NoCache = true
                    }
                }
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        // no-cache responses are still stored
        var content = await client.GetStringAsync("http://example.com/nocache");
        await Assert.That(content).IsEqualTo("content");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);
    }

    [Test]
    public async Task HttpClientFactory_NamedClient()
    {
        var path = CachePath();
        using var cache = new ReplicantCache(path);
        var services = new ServiceCollection();
        services.AddSingleton(cache);
        services.AddHttpClient("CachedClient")
            .ConfigurePrimaryHttpMessageHandler(
                () => new MockHttpMessageHandler(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("factory content"),
                        Headers = { CacheControl = CacheHeaders.OneDay }
                    }))
            .AddHttpMessageHandler(
                p => new ReplicantHandler(p.GetRequiredService<ReplicantCache>()));

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("CachedClient");

        var content1 = await client.GetStringAsync("http://example.com/factory");
        await Assert.That(content1).IsEqualTo("factory content");

        // Second request served from cache
        var content2 = await client.GetStringAsync("http://example.com/factory");
        await Assert.That(content2).IsEqualTo("factory content");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);
    }

    [Test]
    public async Task HttpClientFactory_SharedCache()
    {
        var path = CachePath();
        using var cache = new ReplicantCache(path);
        var services = new ServiceCollection();
        services.AddSingleton(cache);
        services.AddHttpClient("Client1")
            .ConfigurePrimaryHttpMessageHandler(
                () => new MockHttpMessageHandler(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("shared content"),
                        Headers = { CacheControl = CacheHeaders.OneDay }
                    }))
            .AddHttpMessageHandler(
                p => new ReplicantHandler(p.GetRequiredService<ReplicantCache>()));
        services.AddHttpClient("Client2")
            .ConfigurePrimaryHttpMessageHandler(() => new MockHttpMessageHandler())
            .AddHttpMessageHandler(
                p => new ReplicantHandler(p.GetRequiredService<ReplicantCache>()));

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        // Client1 fetches and caches
        using var client1 = factory.CreateClient("Client1");
        var content1 = await client1.GetStringAsync("http://example.com/shared");
        await Assert.That(content1).IsEqualTo("shared content");

        // Client2 serves from the shared cache (mock has no responses)
        using var client2 = factory.CreateClient("Client2");
        var content2 = await client2.GetStringAsync("http://example.com/shared");
        await Assert.That(content2).IsEqualTo("shared content");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);
    }

    [Test]
    public async Task HttpClientFactory_NonGetPassthrough()
    {
        var path = CachePath();
        using var cache = new ReplicantCache(path);
        var services = new ServiceCollection();
        services.AddSingleton(cache);
        services.AddHttpClient("CachedClient")
            .ConfigurePrimaryHttpMessageHandler(
                () => new MockHttpMessageHandler(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("post response")
                    }))
            .AddHttpMessageHandler(
                p => new ReplicantHandler(p.GetRequiredService<ReplicantCache>()));

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("CachedClient");

        var response = await client.PostAsync(
            "http://example.com/post",
            new StringContent("body"));
        var content = await response.Content.ReadAsStringAsync();
        await Assert.That(content).IsEqualTo("post response");

        // POST should not be cached
        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(0);
    }

    [Test]
    public async Task DuplicateDirectory_Throws()
    {
        var path = CachePath();
        using var handler1 = new ReplicantHandler(path, new MockHttpMessageHandler());

        await Assert.That(() => new ReplicantHandler(path, new MockHttpMessageHandler())).ThrowsExactly<Exception>();
    }

    [Test]
    public void DuplicateDirectory_AfterDispose_Allowed()
    {
        var path = CachePath();
        var handler1 = new ReplicantHandler(path, new MockHttpMessageHandler());
        handler1.Dispose();

        // After dispose, same directory can be reused
        using var handler2 = new ReplicantHandler(path, new MockHttpMessageHandler());
    }

    [Test]
    public async Task DuplicateDirectory_SharedCache_Throws()
    {
        var path = CachePath();
        using var cache = new ReplicantCache(path);

        await Assert.That(() => new ReplicantCache(path)).ThrowsExactly<Exception>();
    }

    [Test]
    public void DuplicateDirectory_SharedCache_AfterDispose_Allowed()
    {
        var path = CachePath();
        var cache1 = new ReplicantCache(path);
        cache1.Dispose();

        using var cache2 = new ReplicantCache(path);
    }

    [Test]
    public async Task DuplicateDirectory_HandlerAndCache_Throws()
    {
        var path = CachePath();
        using var handler = new ReplicantHandler(path, new MockHttpMessageHandler());

        await Assert.That(() => new ReplicantCache(path)).ThrowsExactly<Exception>();
    }

    [Test]
    public void DuplicateDirectory_SharedCacheHandler_DoesNotThrow()
    {
        var path = CachePath();
        // Multiple handlers sharing a ReplicantCache should not throw
        using var cache = new ReplicantCache(path);
        using var handler1 = new ReplicantHandler(cache);
        using var handler2 = new ReplicantHandler(cache);
    }

    [Test]
    public Task AddReplicantCache_CalledTwice_Throws()
    {
        var path = CachePath();
        var services = new ServiceCollection();
        services.AddReplicantCache(path);

        return Throws(() => services.AddReplicantCache(path));
    }

    [Test]
    public Task AddReplicantCaching_WithoutCache_Throws()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("CachedClient")
            .AddReplicantCaching();

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        return Throws(() => factory.CreateClient("CachedClient"));
    }

    [Test]
    public async Task Cache404_Stores()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner, cache404: true);
        using var client = new HttpClient(handler);

        // First request: 404 is stored to cache
        using var response1 = await client.GetAsync("http://example.com/missing");
        await Assert.That(response1.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var content1 = await response1.Content.ReadAsStringAsync();
        await Assert.That(content1).IsEqualTo("not found");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);

        // Second request served from cache, status code preserved
        using var response2 = await client.GetAsync("http://example.com/missing");
        await Assert.That(response2.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var content2 = await response2.Content.ReadAsStringAsync();
        await Assert.That(content2).IsEqualTo("not found");
    }

    [Test]
    public async Task Cache404_Disabled_ReturnsResponse()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("http://example.com/missing404");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("not found");
        await Assert.That(Directory.GetFiles(path, "*.bin")).IsEmpty();
    }

    [Test]
    public async Task NonSuccess_ReturnsResponseWithHeaders()
    {
        var path = CachePath();
        var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("slow down")
        };
        tooMany.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
        tooMany.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        var inner = new MockHttpMessageHandler(tooMany);
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("http://example.com/rate-limited");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(response.Headers.RetryAfter!.Delta).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(response.Headers.GetValues("X-RateLimit-Remaining").Single()).IsEqualTo("0");
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("slow down");
        await Assert.That(Directory.GetFiles(path, "*.bin")).IsEmpty();
    }

    [Test]
    public async Task NonSuccess_Sync_ReturnsResponse()
    {
        var path = CachePath();
        var inner = new SyncHandler(
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("forbidden")
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);

        using var request = new HttpRequestMessage(HttpMethod.Get, "http://example.com/forbidden-sync");
        using var response = client.Send(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(Directory.GetFiles(path, "*.bin")).IsEmpty();
    }

    [Test]
    public async Task Revalidation_NonSuccess_ReturnsResponse_KeepsCachedEntry()
    {
        var path = CachePath();
        var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("")
        };
        unauthorized.Headers.WwwAuthenticate.Add(new("Bearer"));
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached")
            },
            unauthorized);
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/revalidate-401";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");

        using var response = await client.GetAsync(uri);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(response.Headers.WwwAuthenticate.Single().Scheme).IsEqualTo("Bearer");
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();
    }

    [Test]
    public async Task Revalidation_NonSuccessWithNoCache_NotStored()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached")
            },
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("denied"),
                Headers = { CacheControl = new() { NoCache = true } }
            },
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent("")
            });
        using var handler = new ReplicantHandler(path, inner);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/revalidate-401-no-cache";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");

        using (var response = await client.GetAsync(uri))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }

        // The 401 must not have replaced the cached entry
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");
    }

    [Test]
    public async Task Revalidation_NonSuccess_WithStaleIfError_ReturnsStale()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached")
            },
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("")
            });
        using var handler = new ReplicantHandler(path, inner, staleIfError: true);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/revalidate-429-stale";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");

        using var response = await client.GetAsync(uri);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("cached");
    }

    class SyncHandler(HttpResponseMessage response) :
        HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel) =>
            response;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel) =>
            Task.FromResult(response);
    }

    [Test]
    public async Task Cache404_IsSuccessStatusCode_False()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner, cache404: true);
        using var client = new HttpClient(handler);

        // First request: fresh 404 from server, stored to cache
        using var response1 = await client.GetAsync("http://example.com/isSuccess");
        await Assert.That(response1.IsSuccessStatusCode).IsFalse();

        // Second request: served from cache, still not successful
        using var response2 = await client.GetAsync("http://example.com/isSuccess");
        await Assert.That(response2.IsSuccessStatusCode).IsFalse();
    }

    [Test]
    public async Task Cache404_EnsureSuccessStatusCode_Throws()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner, cache404: true);
        using var client = new HttpClient(handler);

        // First request: fresh 404, stored to cache
        using var response1 = await client.GetAsync("http://example.com/ensureSuccess");
        await Assert.That(() => response1.EnsureSuccessStatusCode()).ThrowsExactly<HttpRequestException>();

        // Second request: cached 404, still throws
        using var response2 = await client.GetAsync("http://example.com/ensureSuccess");
        await Assert.That(() => response2.EnsureSuccessStatusCode()).ThrowsExactly<HttpRequestException>();
    }

    [Test]
    public async Task Cache200_IsSuccessStatusCode_True()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok"),
                Headers = { CacheControl = CacheHeaders.OneDay }
            });
        using var handler = new ReplicantHandler(path, inner, cache404: true);
        using var client = new HttpClient(handler);

        // First request: fresh 200, stored to cache
        using var response1 = await client.GetAsync("http://example.com/success200");
        await Assert.That(response1.IsSuccessStatusCode).IsTrue();
        response1.EnsureSuccessStatusCode();

        // Second request: served from cache, still successful
        using var response2 = await client.GetAsync("http://example.com/success200");
        await Assert.That(response2.IsSuccessStatusCode).IsTrue();
        response2.EnsureSuccessStatusCode();
    }

    [Test]
    public async Task MinFreshness_SkipsRevalidation()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("original content")
            },
            // If revalidation happens, this would change the content
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("updated content")
            });
        using var handler = new ReplicantHandler(path, inner, minFreshness: TimeSpan.FromHours(1));
        using var client = new HttpClient(handler);

        // First request: stored
        var content1 = await client.GetStringAsync("http://example.com/minfresh");
        await Assert.That(content1).IsEqualTo("original content");

        // Expire the cached file (server expiry in the past)
        var binFile = Directory.GetFiles(path, "*.bin").Single();
        File.SetLastWriteTimeUtc(binFile, new(2020, 1, 1));

        // Second request: expired per server headers, but minFreshness keeps it fresh
        var content2 = await client.GetStringAsync("http://example.com/minfresh");
        await Assert.That(content2).IsEqualTo("original content");
    }

    [Test]
    public async Task MinFreshness_RevalidatesWhenStale()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("original content")
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("updated content")
            });
        using var handler = new ReplicantHandler(path, inner, minFreshness: TimeSpan.FromMilliseconds(1));
        using var client = new HttpClient(handler);

        // First request: stored
        var content1 = await client.GetStringAsync("http://example.com/minfreshstale");
        await Assert.That(content1).IsEqualTo("original content");

        // Expire the cached file and wait for minFreshness to elapse
        var binFile = Directory.GetFiles(path, "*.bin").Single();
        File.SetLastWriteTimeUtc(binFile, new(2020, 1, 1));
        File.SetCreationTimeUtc(binFile, new(2020, 1, 1));
        await Task.Delay(10);

        // Second request: both server expiry and minFreshness elapsed, revalidates
        var content2 = await client.GetStringAsync("http://example.com/minfreshstale");
        await Assert.That(content2).IsEqualTo("updated content");
    }

    [Test]
    public async Task AddReplicantCaching_MinFreshness_SkipsRevalidation()
    {
        var path = CachePath();
        var services = new ServiceCollection();
        services.AddReplicantCache(path);
        services.AddHttpClient("CachedClient")
            .ConfigurePrimaryHttpMessageHandler(
                () => new MockHttpMessageHandler(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("original content")
                    },
                    // If revalidation happens, this would change the content
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("updated content")
                    }))
            .AddReplicantCaching(minFreshness: TimeSpan.FromHours(1));

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("CachedClient");
        var uri = "http://example.com/factory-minfresh";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("original content");

        // No expiry headers, so without minFreshness this would revalidate
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("original content");
    }

    [Test]
    public async Task Cache404_SharedCache()
    {
        var path = CachePath();
        using var cache = new ReplicantCache(path);
        var services = new ServiceCollection();
        services.AddSingleton(cache);
        services.AddHttpClient("CachedClient")
            .ConfigurePrimaryHttpMessageHandler(
                () => new MockHttpMessageHandler(
                    new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("not found")
                    }))
            .AddHttpMessageHandler(
                p => new ReplicantHandler(p.GetRequiredService<ReplicantCache>(), cache404: true));

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("CachedClient");

        using var response = await client.GetAsync("http://example.com/cache404shared");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var content = await response.Content.ReadAsStringAsync();
        await Assert.That(content).IsEqualTo("not found");

        var binFiles = Directory.GetFiles(path, "*.bin");
        await Assert.That(binFiles.Length).IsEqualTo(1);
    }

    [Test]
    public async Task MoveToFinalLocation_Fallback_WritesToCacheDirectory()
    {
        var path = CachePath();
        var fixedDate = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Both responses must produce the same cache filename so the second
        // move tries to overwrite the locked file and hits the fallback path.
        // Same Last-Modified + same ETag (none) + same URI = same filename.
        var response1 = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("original")
        };
        response1.Content.Headers.LastModified = fixedDate;
        response1.Headers.CacheControl = new()
        {
            Public = true,
            MaxAge = TimeSpan.FromSeconds(1)
        };

        var response2 = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("updated")
        };
        response2.Content.Headers.LastModified = fixedDate;
        response2.Headers.CacheControl = new()
        {
            Public = true,
            MaxAge = TimeSpan.FromDays(1)
        };

        var inner = new MockHttpMessageHandler(response1, response2);
        using var handler = new ReplicantHandler(path, inner, staleIfError: false);
        using var client = new HttpClient(handler);

        // First request: caches the response
        var result1 = await client.GetAsync("http://example.com/fallback-test");
        await result1.Content.ReadAsStringAsync();
        result1.Dispose();

        // Lock both cached files so the second store triggers the fallback path
        var binFile = Directory.GetFiles(path, "*.bin").Single();
        var jsonFile = Directory.GetFiles(path, "*.json").Single();
        using (new FileStream(binFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (new FileStream(jsonFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Wait for the entry to expire
            await Task.Delay(1500);

            // Second request: revalidation stores new content, File.Move fails due to lock
            using var result2 = await client.GetAsync("http://example.com/fallback-test");
            var content2 = await result2.Content.ReadAsStringAsync();
            await Assert.That(content2).IsEqualTo("updated");
        }

        // All .bin and .json files should be in the cache directory, not the working directory
        var allBinFiles = Directory.GetFiles(path, "*.bin");
        var allJsonFiles = Directory.GetFiles(path, "*.json");
        await Assert.That(allBinFiles.Length > 0).IsTrue();
        await Assert.That(allJsonFiles.Length > 0).IsTrue();

        foreach (var file in allBinFiles.Concat(allJsonFiles))
        {
            await Assert.That(Path.GetDirectoryName(file)).IsEqualTo(Path.GetFullPath(path));
        }

        // Verify no cache files leaked to the working directory
        var cwd = Directory.GetCurrentDirectory();
        if (cwd != Path.GetFullPath(path))
        {
            // Cache files match the pattern: {sha1hash}_*
            var leaked = Directory.GetFiles(cwd, "*.bin")
                .Concat(Directory.GetFiles(cwd, "*.json"))
                .Where(_ => Path.GetFileName(_).Length > 40 && Path.GetFileName(_)[40] == '_')
                .ToList();
            await Assert.That(leaked.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ShouldReturnStaleIfError_HttpRequestException_WithStale()
    {
        var cancel = new CancelSource().Token;
        await Assert.That(CacheStore.ShouldReturnStaleIfError(true, new HttpRequestException(), cancel)).IsTrue();
    }

    [Test]
    public async Task ShouldReturnStaleIfError_HttpRequestException_WithoutStale()
    {
        var cancel = new CancelSource().Token;
        await Assert.That(CacheStore.ShouldReturnStaleIfError(false, new HttpRequestException(), cancel)).IsFalse();
    }

    [Test]
    public async Task ShouldReturnStaleIfError_Timeout_WithStale()
    {
        // TaskCanceledException from a timeout (not user cancellation)
        var cancel = new CancelSource().Token;
        await Assert.That(CacheStore.ShouldReturnStaleIfError(true, new TaskCanceledException(), cancel)).IsTrue();
    }

    [Test]
    public async Task ShouldReturnStaleIfError_Timeout_WithoutStale()
    {
        var cancel = new CancelSource().Token;
        await Assert.That(CacheStore.ShouldReturnStaleIfError(false, new TaskCanceledException(), cancel)).IsFalse();
    }

    [Test]
    public async Task ShouldReturnStaleIfError_UserCancellation_WithStale()
    {
        // User-initiated cancellation should NOT return stale
        var cts = new CancelSource();
        cts.Cancel();
        await Assert.That(CacheStore.ShouldReturnStaleIfError(true, new TaskCanceledException(), cts.Token)).IsFalse();
    }

    [Test]
    public async Task ShouldReturnStaleIfError_OtherException_WithStale()
    {
        var cancel = new CancelSource().Token;
        await Assert.That(CacheStore.ShouldReturnStaleIfError(true, new InvalidOperationException(), cancel)).IsFalse();
    }

    [Test]
    public async Task ExpiredEntry_SendsConditionalHeaders()
    {
        var path = CachePath();
        var mock = new MockHttpClient(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("new content")
            });

        await using var cache = new HttpCache(path, mock);

        // Seed cache with an expired entry that has an etag
        await cache.AddItemAsync(
            "http://test/resource",
            "original content",
            expiry: DateTimeOffset.UtcNow.AddDays(-1),
            modified: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            etag: "\"test-etag\"");

        // Download should revalidate the expired entry and send conditional headers
        using var result = await cache.DownloadAsync("http://test/resource");

        var request = mock.Requests.Single();
        await Assert.That(request.Headers.IfModifiedSince).IsNotNull();
        await Assert.That(request.Headers.TryGetValues("If-None-Match", out _)).IsTrue();
    }
}
