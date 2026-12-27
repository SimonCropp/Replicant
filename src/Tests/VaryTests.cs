// ReSharper disable ShortLivedHttpClient

public class VaryTests
{
    static string uri = "http://example.com/vary";

    public enum Via
    {
        Handler,
        HttpCache
    }

    [Test]
    [MatrixDataSource]
    public async Task DifferentValues_AreCachedSeparately(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync,
        [Matrix("GET", "HEAD", "QUERY")] string method)
    {
        using var directory = new TempDirectory();
        // Both representations have the same date and no ETag, so only the variant tells their files apart
        var server = new VaryServer("Accept", echo: "Accept")
        {
            LastModified = DateTimeOffset.UtcNow.AddDays(-1)
        };
        using var cache = new Cache(via, sync, directory, server);

        // All within max-age, so each is only requested once
        for (var i = 0; i < 2; i++)
        {
            await Assert.That(await cache.Send(method, ("Accept", "application/json"))).IsEqualTo("application/json #1");
            await Assert.That(await cache.Send(method, ("Accept", "text/html"))).IsEqualTo("text/html #2");
            // A missing header only matches a missing header
            await Assert.That(await cache.Send(method)).IsEqualTo("none #3");
        }

        await Assert.That(server.Received.Count).IsEqualTo(3);
        await Assert.That(ContentFiles(directory).Length).IsEqualTo(3);
    }

    [Test]
    [MatrixDataSource]
    public async Task HeaderNotNamed_IsIgnored(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Get("en", ("X-Other", "a"))).IsEqualTo("en #1");
        await Assert.That(await cache.Get("en", ("X-Other", "b"))).IsEqualTo("en #1");
        await Assert.That(server.Received).HasSingleItem();
    }

    [Test]
    [MatrixDataSource]
    public async Task EveryNamedHeader_MustMatch(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("X-Other, Accept-Language");
        using var cache = new Cache(via, sync, directory, server);

        for (var i = 0; i < 2; i++)
        {
            await Assert.That(await cache.Get("en", ("X-Other", "a"))).IsEqualTo("en #1");
            await Assert.That(await cache.Get("en", ("X-Other", "b"))).IsEqualTo("en #2");
            await Assert.That(await cache.Get("de", ("X-Other", "a"))).IsEqualTo("de #3");
            await Assert.That(await cache.Get("en")).IsEqualTo("en #4");
        }

        await Assert.That(server.Received.Count).IsEqualTo(4);
    }

    // What the server varies on is not the same for each representation
    [Test]
    public async Task EachResponse_IsMatchedByItsOwnVary()
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(Via.Handler, false, directory, server);

        await Assert.That(await cache.Get("en", ("X-Other", "a"))).IsEqualTo("en #1");
        server.Vary = "Accept-Language, X-Other";
        await Assert.That(await cache.Get("de", ("X-Other", "a"))).IsEqualTo("de #2");

        await Assert.That(await cache.Get("en", ("X-Other", "b"))).IsEqualTo("en #1");
        await Assert.That(await cache.Get("de", ("X-Other", "a"))).IsEqualTo("de #2");
        await Assert.That(await cache.Get("de", ("X-Other", "b"))).IsEqualTo("de #3");
    }

    [Test]
    [MatrixDataSource]
    public async Task Expired_RevalidatesOwnVariant(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync,
        [Matrix("GET", "HEAD", "QUERY")] string method)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language")
        {
            Version = 1
        };
        using var cache = new Cache(via, sync, directory, server);
        Task<string> Send(string language) => cache.Send(method, ("Accept-Language", language));

        await Assert.That(await Send("en")).IsEqualTo("en #1");
        await Assert.That(await Send("de")).IsEqualTo("de #2");
        Expire(directory);

        // The server answers 304 to each, which makes only that variant fresh
        await Assert.That(await Send("en")).IsEqualTo("en #1");
        await Assert.That(await Send("en")).IsEqualTo("en #1");
        await Assert.That(await Send("de")).IsEqualTo("de #2");
        await Assert.That(await Send("de")).IsEqualTo("de #2");
        await Assert.That(server.Received)
            .IsEquivalentTo(
                new[]
                {
                    "en",
                    "de",
                    "en If-None-Match:\"en1\" If-Modified-Since",
                    "de If-None-Match:\"de1\" If-Modified-Since"
                },
                CollectionOrdering.Matching);

        // Changed content replaces its own variant, and leaves the other
        Expire(directory);
        server.Version = 2;
        await Assert.That(await Send("en")).IsEqualTo("en #5");
        await Assert.That(ContentFiles(directory).Length).IsEqualTo(2);
        server.Version = 1;
        await Assert.That(await Send("de")).IsEqualTo("de #2");
    }

    [Test]
    [MatrixDataSource]
    public async Task Any_IsRevalidatedOnEveryUse(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync,
        [Matrix("GET", "HEAD", "QUERY")] string method)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("*")
        {
            Version = 1
        };
        using var cache = new Cache(via, sync, directory, server, minFreshness: TimeSpan.FromDays(1));

        await Assert.That(await cache.Send(method)).IsEqualTo("none #1");
        await Assert.That(await cache.Send(method)).IsEqualTo("none #1");
        server.Version = 2;
        await Assert.That(await cache.Send(method)).IsEqualTo("none #3");

        await Assert.That(server.Received)
            .IsEquivalentTo(
                new[]
                {
                    "none",
                    "none If-None-Match:\"none1\" If-Modified-Since",
                    "none If-None-Match:\"none1\" If-Modified-Since"
                },
                CollectionOrdering.Matching);
        await Assert.That(ContentFiles(directory)).HasSingleItem();
    }

    [Test]
    [MatrixDataSource]
    public async Task Any_IsNotUsedOnError(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync,
        [Matrix(false, true)] bool networkError)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("*")
        {
            Version = 1
        };
        using var cache = new Cache(via, sync, directory, server, staleIfError: true);

        await Assert.That(await cache.Send("GET")).IsEqualTo("none #1");

        server.Failures = 1;
        server.NetworkError = networkError;
        await Assert.That(await cache.Send("GET")).IsEqualTo(networkError ? "network error" : "503");
    }

    // The date is no reason to trust a 304, since another representation can have the same one
    [Test]
    [MatrixDataSource]
    public async Task Any_WithoutEtag_IsNotStored(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("*")
        {
            LastModified = DateTimeOffset.UtcNow.AddDays(-1)
        };
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Send("GET")).IsEqualTo("none #1");
        await Assert.That(await cache.Send("GET")).IsEqualTo("none #2");
        await Assert.That(server.Received).IsEquivalentTo(new[] { "none", "none" }, CollectionOrdering.Matching);
        await Assert.That(Directory.GetFiles(directory)).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task VariantIsUsedOnError(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server, staleIfError: true);

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        Expire(directory);
        server.Failures = 2;

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        // Another representation is not an answer, not even a stale one
        await Assert.That(await cache.Get("de")).IsEqualTo("503");
    }

    // Written by a version that did not record what the response varied on
    static void WriteOldEntry(string directory, string vary, bool expired, string etag = "Sold")
    {
        var pair = FilePair.FromContentFile(
            Path.Combine(directory, $"{Hash.Compute(uri)}_2026-01-01T000000_{etag}.bin"));
        File.WriteAllText(pair.Content, "old");
        var meta = MetaData.FromEnumerables(
            uri,
            [
                new("Vary", [vary]),
                new("Cache-Control", ["max-age=86400"])
            ],
            [],
            [],
            HttpStatusCode.OK);
        File.WriteAllText(pair.Meta, System.Text.Json.JsonSerializer.Serialize(meta));
        pair.SetExpiry(DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1));
    }

    [Test]
    [MatrixDataSource]
    public async Task OldEntry_IsServedWhileFresh(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        WriteOldEntry(directory, "Accept-Language", expired: false);
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Get("en")).IsEqualTo("old");
        await Assert.That(await cache.Get("de")).IsEqualTo("old");
        await Assert.That(server.Received).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task OldEntry_IsReplacedOnceExpired(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        WriteOldEntry(directory, "Accept-Language", expired: true);
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server, staleIfError: true);

        // Still there if the server is not
        server.Failures = 1;
        await Assert.That(await cache.Get("en")).IsEqualTo("old");

        await Assert.That(await cache.Get("en")).IsEqualTo("en #2");
        await Assert.That(ContentFiles(directory)).HasSingleItem();
        await Assert.That(await cache.Get("de")).IsEqualTo("de #3");
        await Assert.That(await cache.Get("en")).IsEqualTo("en #2");

        // No conditional headers, since a 304 would have made it fresh for every request again
        await Assert.That(server.Received)
            .IsEquivalentTo(new[] { "en", "en", "de" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("Sold", "none If-None-Match:\"old\" If-Modified-Since")]
    [Arguments("", "none")]
    public async Task OldEntry_VaryAny_IsRevalidated(string etag, string received)
    {
        using var directory = new TempDirectory();
        WriteOldEntry(directory, "*", expired: false, etag);
        var server = new VaryServer("*")
        {
            Version = 1
        };
        using var cache = new Cache(Via.Handler, false, directory, server);

        await Assert.That(await cache.Send("GET")).IsEqualTo("none #1");
        await Assert.That(server.Received.Single()).IsEqualTo(received);
    }

    // The caller's own conditional header got the 304, so it is not about the stored response
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OldEntry_NotModifiedForCallersEtag_IsReturned(bool sync)
    {
        using var directory = new TempDirectory();
        WriteOldEntry(directory, "Accept-Language", expired: true);
        var server = new VaryServer("Accept-Language")
        {
            Version = 1
        };
        using var cache = new Cache(Via.Handler, sync, directory, server);

        await Assert.That(await cache.Get("en", ("If-None-Match", "\"en1\""))).IsEqualTo("304");
        // Not made fresh by that 304
        await Assert.That(await cache.Get("de")).IsEqualTo("de #2");
    }

    // Some servers only send Vary when the request has the header
    [Test]
    [MatrixDataSource]
    public async Task ResponseWithoutVary_IsUsedWhenNoVariantMatches(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        server.Vary = null;
        await Assert.That(await cache.Send("GET")).IsEqualTo("none #2");

        // The variant is preferred, even though the other response is newer
        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        await Assert.That(await cache.Send("GET")).IsEqualTo("none #2");
        await Assert.That(await cache.Get("de")).IsEqualTo("none #2");
        await Assert.That(server.Received.Count).IsEqualTo(2);
    }

    [Test]
    [MatrixDataSource]
    public async Task VaryDropped_ReplacesVariant(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        Expire(directory);
        server.Vary = null;

        await Assert.That(await cache.Get("en")).IsEqualTo("en #2");
        await Assert.That(await cache.Get("de")).IsEqualTo("en #2");
        await Assert.That(ContentFiles(directory)).HasSingleItem();
    }

    [Test]
    [MatrixDataSource]
    public async Task NotModifiedWithNewVary_StaysExpired(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer(null)
        {
            Version = 1,
            EtagIgnoresHeader = true
        };
        using var cache = new Cache(via, sync, directory, server);

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        Expire(directory);
        server.Vary = "Accept-Language";

        // The server confirms the response for this request
        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        // That does not make it the answer to another
        server.EtagIgnoresHeader = false;
        await Assert.That(await cache.Get("de")).IsEqualTo("de #3");
    }

    // Any header can hold a secret, so no value is written
    [Test]
    [MatrixDataSource]
    public async Task RequestHeaderValues_AreNotWritten(
        [Matrix] Via via,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Authorization, Cookie, X-Api-Key", echo: "X-Other");
        using var cache = new Cache(via, sync, directory, server);
        (string, string)[] headers =
        [
            ("Authorization", "Bearer secret1"),
            ("Cookie", "session=secret2"),
            ("X-Api-Key", "secret3")
        ];

        await Assert.That(await cache.Send("GET", headers)).IsEqualTo("none #1");
        await Assert.That(await cache.Send("GET", headers)).IsEqualTo("none #1");
        headers[0] = ("Authorization", "Bearer secret4");
        await Assert.That(await cache.Send("GET", headers)).IsEqualTo("none #2");

        var files = Directory.GetFiles(directory);
        await Assert.That(files.Length).IsEqualTo(4);
        foreach (var file in files)
        {
            await Assert.That(file).DoesNotContain("secret");
            await Assert.That(await File.ReadAllTextAsync(file)).DoesNotContain("secret");
        }
    }

    // A header on several lines means the same as one line with the values separated by commas
    [Test]
    public async Task ValuesOnSeveralLines_MatchOneLine()
    {
        var key = CacheKey.ForGet(new(uri));
        var several = Headers(_ =>
        {
            _.Add("X-Custom", " a");
            _.Add("X-Custom", "b ");
        });
        var one = Headers(_ => _.Add("x-custom", "a, b"));

        await Assert.That(several.GetVariant(key, ParseVary("X-Custom")))
            .IsEqualTo(one.GetVariant(key, ParseVary("X-Custom")));
    }

    [Test]
    public async Task VaryWrittenDifferently_IsTheSameVariant()
    {
        var key = CacheKey.ForGet(new(uri));
        var headers = Headers(_ =>
        {
            _.Add("X-One", "1");
            _.Add("X-Two", "2");
        });

        string[] variants =
        [
            headers.GetVariant(key, ParseVary("X-One, X-Two")),
            headers.GetVariant(key, ParseVary("x-two,x-one")),
            headers.GetVariant(key, ParseVary("X-Two", "X-One", "X-Two"))
        ];

        await Assert.That(variants.Distinct()).HasSingleItem();
    }

    // The same characters split differently between the parts that are hashed
    [Test]
    public async Task Variants_AreDistinct()
    {
        var key = CacheKey.ForGet(new(uri));
        var vary = ParseVary("X-One, X-Two");
        string[] variants =
        [
            Headers(_ => { }).GetVariant(key, vary),
            Headers(_ => _.Add("X-One", "")).GetVariant(key, vary),
            Headers(_ => _.Add("X-Two", "")).GetVariant(key, vary),
            Headers(_ => _.Add("X-One", "a")).GetVariant(key, vary),
            Headers(_ => _.Add("X-One", "A")).GetVariant(key, vary),
            Headers(_ => _.Add("X-Two", "a")).GetVariant(key, vary),
            Headers(_ => _.Add("X-One", "ax-two")).GetVariant(key, vary),
            // The URI is part of it, so a secret does not give the same variant everywhere
            Headers(_ => _.Add("X-One", "a")).GetVariant(CacheKey.ForGet(new($"{uri}/other")), vary)
        ];

        await Assert.That(variants.Distinct().Count()).IsEqualTo(variants.Length);
    }

    static RequestHeaders Headers(Action<HttpRequestHeaders> add)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        add(request.Headers);
        return new(request);
    }

    static Vary ParseVary(params string[] values)
    {
        using var response = new HttpResponseMessage();
        response.Headers.Add("Vary", values);
        return Vary.FromResponse(response);
    }

    [Test]
    public async Task UnreadableMetadata_IsNotAMatch()
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var cache = new Cache(Via.HttpCache, false, directory, server);

        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        await File.WriteAllTextAsync(Directory.GetFiles(directory, "*.json").Single(), "{");

        await Assert.That(await cache.Get("en")).IsEqualTo("en #2");
        await Assert.That(await cache.Get("en")).IsEqualTo("en #2");
    }

    [Test]
    public async Task PurgeOld_CountsEachVariant()
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("X-Other", echo: "X-Other");
        using var handler = new ReplicantHandler(directory, server, maxEntries: 100);
        using var client = new HttpClient(handler);
        for (var i = 0; i < 105; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("X-Other", i.ToString());
            using var response = await client.SendAsync(request);
        }

        await Assert.That(ContentFiles(directory).Length).IsEqualTo(105);
        handler.PurgeOld();
        await Assert.That(ContentFiles(directory).Length).IsEqualTo(100);
        handler.Purge();
        await Assert.That(Directory.GetFiles(directory)).IsEmpty();
    }

    [Test]
    public async Task EntryStoredByHandler_IsFoundByHttpCache()
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using (var handler = new Cache(Via.Handler, false, directory, server))
        {
            await Assert.That(await handler.Get("en")).IsEqualTo("en #1");
        }

        using var cache = new Cache(Via.HttpCache, false, directory, server);
        await Assert.That(await cache.Get("en")).IsEqualTo("en #1");
        await Assert.That(server.Received).HasSingleItem();
    }

    // A header added after ReplicantHandler is not known when the cache is read, so it cannot be compared
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeaderAddedByInnerHandler_IsNotCompared(bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language, X-Token");
        using var handler = new ReplicantHandler(directory, new TokenHandler(server));
        using var client = new HttpClient(handler);

        for (var i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("Accept-Language", "en");
            using var response = sync
                ? client.Send(request)
                : await client.SendAsync(request);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("en #1");
        }

        await Assert.That(server.Received).HasSingleItem();
    }

    class TokenHandler(HttpMessageHandler inner) :
        DelegatingHandler(inner)
    {
        int count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel)
        {
            AddToken(request);
            return base.SendAsync(request, cancel);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel)
        {
            AddToken(request);
            return base.Send(request, cancel);
        }

        void AddToken(HttpRequestMessage request) =>
            request.Headers.Add("X-Token", $"token{++count}");
    }

    // HttpClient only adds its default headers when it sends the request
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpCache_ComparesDefaultRequestHeaders(bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(directory, client);
        async Task<string> Get(Action<HttpRequestMessage>? modifyRequest = null) =>
            sync
                ? cache.String(uri, modifyRequest: modifyRequest)
                : await cache.StringAsync(uri, modifyRequest: modifyRequest);

        client.DefaultRequestHeaders.Add("Accept-Language", "en");
        await Assert.That(await Get()).IsEqualTo("en #1");
        await Assert.That(await Get()).IsEqualTo("en #1");

        // The header of the request wins over the default
        await Assert.That(await Get(_ => _.Headers.Add("Accept-Language", "de"))).IsEqualTo("de #2");
        await Assert.That(await Get(_ => _.Headers.Add("Accept-Language", "en"))).IsEqualTo("en #1");

        client.DefaultRequestHeaders.Remove("Accept-Language");
        client.DefaultRequestHeaders.Add("Accept-Language", "de");
        await Assert.That(await Get()).IsEqualTo("de #2");
        await Assert.That(server.Received.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpCache_OnlyGetsAClientWhenNeeded(bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer(null);
        using var client = new HttpClient(server);
        var count = 0;
        await using var cache = new HttpCache(
            directory,
            () =>
            {
                count++;
                return client;
            });
        async Task Get(string uri)
        {
            if (sync)
            {
                cache.String(uri);
            }
            else
            {
                await cache.StringAsync(uri);
            }
        }

        // A response that does not vary is found without the default headers of the client
        await Get(uri);
        await Get(uri);
        await Assert.That(count).IsEqualTo(1);

        server.Vary = "Accept-Language";
        await Get($"{uri}/varies");
        await Assert.That(count).IsEqualTo(2);
        await Get($"{uri}/varies");
        await Assert.That(count).IsEqualTo(3);
        await Assert.That(server.Received.Count).IsEqualTo(2);

        // One client for both the lookup, which does not match, and the request
        client.DefaultRequestHeaders.Add("Accept-Language", "en");
        await Get($"{uri}/varies");
        await Assert.That(count).IsEqualTo(4);
        await Assert.That(server.Received.Count).IsEqualTo(3);
    }

    // modifyRequest can set another value each time it runs. The one that got the response counts.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpCache_Retry_StoresTheVariantOfTheLastRequest(bool sync)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language")
        {
            Failures = 1
        };
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(directory, client, maxRetries: 1);
        async Task<string> Get(params string[] languages)
        {
            var remaining = new Queue<string>(languages);

            void ModifyRequest(HttpRequestMessage request) =>
                request.Headers.Add("Accept-Language", remaining.Dequeue());

            return sync
                ? cache.String(uri, modifyRequest: ModifyRequest)
                : await cache.StringAsync(uri, modifyRequest: ModifyRequest);
        }

        await Assert.That(await Get("en", "de")).IsEqualTo("de #2");
        await Assert.That(await Get("de")).IsEqualTo("de #2");
        await Assert.That(await Get("en")).IsEqualTo("en #3");
    }

    [Test]
    [Arguments("stream")]
    [Arguments("response")]
    [Arguments("responseSync")]
    public async Task HttpCache_AddItem_AnswersEveryRequest(string overload)
    {
        using var directory = new TempDirectory();
        var server = new VaryServer("Accept-Language");
        using var client = new HttpClient(server);
        await using var cache = new HttpCache(directory, client);
        Task<string> Get(string language) =>
            cache.StringAsync(uri, modifyRequest: _ => _.Headers.Add("Accept-Language", language));

        await Assert.That(await Get("en")).IsEqualTo("en #1");
        await Assert.That(await Get("de")).IsEqualTo("de #2");

        using var added = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("added"),
            Headers =
            {
                CacheControl = CacheHeaders.OneDay
            }
        };
        added.Headers.Add("Vary", "Accept-Language");
        switch (overload)
        {
            case "stream":
                await cache.AddItemAsync(uri, "added", expiry: DateTimeOffset.UtcNow.AddDays(1));
                break;
            case "response":
                await cache.AddItemAsync(uri, added);
                break;
            default:
                cache.AddItem(uri, added);
                break;
        }

        await Assert.That(await Get("en")).IsEqualTo("added");
        await Assert.That(await Get("de")).IsEqualTo("added");
        await Assert.That(await Get("fr")).IsEqualTo("added");
        await Assert.That(ContentFiles(directory)).HasSingleItem();
    }

    static string[] ContentFiles(string directory) =>
        Directory.GetFiles(directory, "*.bin");

    static void Expire(string directory)
    {
        foreach (var file in ContentFiles(directory))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        }
    }

    // Sends the same way through ReplicantHandler and HttpCache. An error gives its status, however it is reported.
    class Cache :
        IDisposable
    {
        bool sync;
        bool staleIfError;
        HttpClient client;
        HttpCache? httpCache;

        public Cache(Via via, bool sync, string directory, HttpMessageHandler server, bool staleIfError = false, TimeSpan? minFreshness = null)
        {
            this.sync = sync;
            this.staleIfError = staleIfError;
            if (via == Via.Handler)
            {
                client = new(new ReplicantHandler(directory, server, staleIfError: staleIfError, minFreshness: minFreshness));
                return;
            }

            client = new(server);
            httpCache = new(directory, client, minFreshness: minFreshness);
        }

        public Task<string> Get(string language, params (string name, string value)[] headers) =>
            Send("GET", [("Accept-Language", language), ..headers]);

        public async Task<string> Send(string method, params (string name, string value)[] headers)
        {
            void Modify(HttpRequestMessage request)
            {
                request.Method = new(method);
                if (method == "QUERY")
                {
                    request.Content = new StringContent("query");
                }

                foreach (var (name, value) in headers)
                {
                    request.Headers.Add(name, value);
                }
            }

            try
            {
                if (httpCache != null)
                {
                    return sync
                        ? httpCache.String(uri, staleIfError, Modify)
                        : await httpCache.StringAsync(uri, staleIfError, Modify);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                Modify(request);
                using var response = sync
                    ? client.Send(request)
                    : await client.SendAsync(request);
                return response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync()
                    : ((int) response.StatusCode).ToString();
            }
            catch (HttpRequestException exception)
            {
                return exception.StatusCode == null
                    ? "network error"
                    : ((int) exception.StatusCode).ToString();
            }
        }

        // The server can be used again by another cache, and there is nothing in it to dispose
        public void Dispose()
        {
            httpCache?.Dispose();
            if (httpCache == null)
            {
                client.Dispose();
            }
        }
    }

    // Answers with the value of a request header, and how many requests it had received by then
    class VaryServer(string? vary, string echo = "Accept-Language") :
        HttpMessageHandler
    {
        public string? Vary { get; set; } = vary;

        // Gives each representation an ETag, which changes with the version
        public int? Version { get; set; }

        // Gives every representation the same ETag
        public bool EtagIgnoresHeader { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public int Failures { get; set; }
        public bool NetworkError { get; set; }
        public List<string> Received { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel) =>
            Task.FromResult(Respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel) =>
            Respond(request);

        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var value = request.Headers.TryGetValues(echo, out var values) ? string.Join(", ", values) : "none";
            var ifNoneMatch = request.Headers.IfNoneMatch.SingleOrDefault()?.Tag;
            var description = value;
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
                if (NetworkError)
                {
                    throw new HttpRequestException("network error");
                }

                return new(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("error")
                };
            }

            string? etag = null;
            if (Version != null)
            {
                etag = EtagIgnoresHeader ? $"\"any{Version}\"" : $"\"{value}{Version}\"";
            }

            var notModified = etag != null && ifNoneMatch == etag;
            var response = new HttpResponseMessage(notModified ? HttpStatusCode.NotModified : HttpStatusCode.OK)
            {
                Content = new StringContent(notModified ? "" : $"{value} #{Received.Count}"),
                Headers =
                {
                    CacheControl = CacheHeaders.OneDay
                }
            };
            if (etag != null)
            {
                response.Headers.ETag = new(etag);
            }

            if (Vary != null)
            {
                response.Headers.Add("Vary", Vary);
            }

            response.Content.Headers.LastModified = LastModified;
            return response;
        }
    }
}
