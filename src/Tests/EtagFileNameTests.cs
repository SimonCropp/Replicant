// ReSharper disable ShortLivedHttpClient

public class EtagFileNameTests
{
    static string root = Path.Combine(Path.GetTempPath(), "ReplicantEtagFileNameTests");
    const string uri = "http://example.com/etag";
    const string date = "2021-03-22T095023";

    static int pathCount;

    // The cases of a test run in parallel, so each needs its own directory
    static string CachePath() =>
        Path.Combine(root, Interlocked.Increment(ref pathCount).ToString());

    [After(Class)]
    public static void Cleanup()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    // Characters that Windows, or every file system, rejects in a file name
    public static IEnumerable<string> RejectedEtags()
    {
        yield return "\"c-Lve95gjOVATpfV8EL5X4/xwjKHE\"";
        yield return "W/\"c-Lve95gjOVATpfV8EL5X4/xwjKHE\"";
        yield return "\"/\"";
        yield return "\"/start\"";
        yield return "\"end/\"";
        yield return "\"a/b/c\"";
        yield return "\"../../up\"";
        yield return "\"a\\b\"";
        yield return "\"a:b\"";
        yield return "\"a*b\"";
        yield return "\"a?b\"";
        yield return "\"a<b\"";
        yield return "\"a>b\"";
        yield return "\"a|b\"";
        yield return "W/\"\\:*?<>|/\"";
        // Not valid ETags, but servers send them, and compare If-None-Match to exactly what they sent
        yield return "a/b==";
        yield return "W/a/b==";
        yield return "\"a\"b\"";
        // Mixed with what escaping produces
        yield return "\"a/b%2Fc%\"";
        yield return "\"a/b_c.d e+f\"";
        yield return "\"a/\u00e9\"";
    }

    // ETags that have always been usable in a file name on every file system, and the names they have always had
    public static IEnumerable<(string etag, string forFile)> AcceptedEtags()
    {
        yield return ("\"tag\"", "Stag");
        yield return ("W/\"tag\"", "Wtag");
        yield return ("\"\"", "S");
        yield return ("W/\"\"", "W");
        yield return ("\"a%2Fb\"", "Sa%2Fb");
        yield return ("W/\"a%2Fb%\"", "Wa%2Fb%");
        yield return ("\"E%22tag%22\"", "SE%22tag%22");
        yield return ("\"Etag\"", "SEtag");
        yield return ("\"Wtag\"", "SWtag");
        yield return ("\"a_b.c d+e=\"", "Sa_b.c d+e=");
        yield return ("\"\u00e9\"", "S\u00e9");
    }

    [Test]
    [MethodDataSource(nameof(RejectedEtags))]
    public async Task Rejected_IsCachedAndRevalidatedWithTheSameEtag(string etag)
    {
        var path = CachePath();
        var server = new EtagServer(etag);
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");
        await Assert.That(server.SentIfNoneMatch).HasSingleItem();

        Expire(path);
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, etag }, CollectionOrdering.Matching);
        await AssertSingleEntry(path);
    }

    [Test]
    public async Task Rejected_IsCachedAndRevalidatedWithTheSameEtag_Sync()
    {
        var etag = "W/\"c-Lve95gjOVATpfV8EL5X4/xwjKHE\"";
        var path = CachePath();
        var server = new EtagServer(etag);
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        void Get()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = client.Send(request);
        }

        Get();
        Get();
        await Assert.That(server.SentIfNoneMatch).HasSingleItem();

        Expire(path);
        Get();

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, etag }, CollectionOrdering.Matching);
        await AssertSingleEntry(path);
    }

    [Test]
    public async Task Rejected_AddItem()
    {
        var etag = "\"c-Lve95gjOVATpfV8EL5X4/xwjKHE\"";
        var path = CachePath();
        var mock = new MockHttpClient(
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent("")
            });
        await using var cache = new HttpCache(path, mock);
        await cache.AddItemAsync(uri, "content", expiry: DateTimeOffset.UtcNow.AddDays(-1), etag: etag);

        await Assert.That(await cache.StringAsync(uri)).IsEqualTo("content");

        var request = await Assert.That(mock.Requests).HasSingleItem();
        await Assert.That(request!.Headers.GetValues("If-None-Match").Single()).IsEqualTo(etag);
        await AssertSingleEntry(path);
    }

    [Test]
    public async Task Rejected_ChangedEtag_ReplacesSupersededEntry()
    {
        var path = CachePath();
        var server = new EtagServer("\"a/1\"");
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await client.GetStringAsync(uri);
        Expire(path);
        server.Etag = "\"a/2\"";
        await client.GetStringAsync(uri);
        Expire(path);
        await client.GetStringAsync(uri);

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"a/1\"", "\"a/2\"" }, CollectionOrdering.Matching);
        await AssertSingleEntry(path);
    }

    [Test]
    public async Task Rejected_WithVary_RevalidatesOwnVariant()
    {
        var path = CachePath();
        var server = new EtagServer("\"a/en\"")
        {
            Vary = "Accept-Language"
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        async Task Get(string language)
        {
            server.Etag = $"\"a/{language}\"";
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept-Language", language);
            using var response = await client.SendAsync(request);
        }

        await Get("en");
        await Get("fr");
        await Get("en");
        await Get("fr");
        await Assert.That(server.SentIfNoneMatch.Count).IsEqualTo(2);

        foreach (var file in Directory.GetFiles(path, "*.bin"))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        }

        await Get("en");
        await Get("fr");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, null, "\"a/en\"", "\"a/fr\"" }, CollectionOrdering.Matching);
        await Assert.That(Directory.GetFiles(path).Length).IsEqualTo(4);
    }

    // The ETag comes from the server, so it must not be able to choose where a file is written
    [Test]
    [Arguments("\"/../../outside\"")]
    [Arguments("\"\\..\\..\\outside\"")]
    public async Task Rejected_CannotWriteOutsideTheCacheDirectory(string etag)
    {
        var parent = CachePath();
        var path = Path.Combine(parent, "cache");
        using var handler = new ReplicantHandler(path, new EtagServer(etag));
        using var client = new HttpClient(handler);

        await client.GetStringAsync(uri);

        await Assert.That(Directory.GetFiles(parent)).IsEmpty();
        await AssertSingleEntry(path);
    }

    // What older versions left behind for an ETag with a directory separator: {end of the etag}{guid}
    [Test]
    [Arguments("xwjKHE")]
    [Arguments("")]
    [Arguments("b_c.d")]
    [Arguments("a_b_c")]
    public async Task PurgeOld_RemovesCutOffFiles(string etagEnd)
    {
        var path = CachePath();
        Directory.CreateDirectory(path);
        var hash = Hash.Compute(uri);
        var guid = Guid.NewGuid();
        WriteEntry(path, $"{etagEnd}{guid}");
        FilePair[] kept =
        [
            WriteEntry(path, $"{hash}_{date}_Stag"),
            WriteEntry(path, $"{hash}_{date}_"),
            WriteEntry(path, $"{hash}_{date}_E%22a%2Fb%22"),
            // Stored under another name since the first was locked
            WriteEntry(path, $"{hash}_{date}_Stag{guid}"),
            WriteEntry(path, $"{hash}_{date}_{guid}"),
            // Stored for a response with a Vary header
            WriteEntry(path, $"{hash}-0123456789abcdef_{date}_Stag"),
            WriteEntry(path, $"{hash}-0123456789abcdef_{date}_Stag{guid}"),
            // Not from a cache
            WriteEntry(path, "other")
        ];

        using var cache = new ReplicantCache(path);
        cache.PurgeOld();

        await Assert.That(Directory.GetFiles(path).Order())
            .IsEquivalentTo(kept.SelectMany(_ => new[] { _.Content, _.Meta }).Order(), CollectionOrdering.Matching);
    }

    // Names on disk are not migrated, so they must not change, and must read back as the same ETag
    [Test]
    [MethodDataSource(nameof(AcceptedEtags))]
    public async Task Accepted_KeepsFileName(string etag, string forFile)
    {
        await Assert.That(Etag.FromHeader(etag).ForFile).IsEqualTo(forFile);
        await Assert.That(Etag.FromFilePart(forFile).ForWeb).IsEqualTo(etag);
    }

    [Test]
    [MethodDataSource(nameof(AcceptedEtags))]
    public async Task Accepted_ExistingEntry_IsFoundAndSendsTheSameEtag(string etag, string forFile)
    {
        var path = CachePath();
        Directory.CreateDirectory(path);
        var pair = WriteEntry(path, $"{Hash.Compute(uri)}_{date}_{forFile}");
        File.SetLastWriteTimeUtc(pair.Content, DateTime.UtcNow.AddDays(-1));

        var server = new EtagServer(etag);
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("stored");
        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new string?[] { etag }, CollectionOrdering.Matching);
    }

    // Only characters that this file system rejects are a reason to change a name
    [Test]
    [Arguments(':')]
    [Arguments('\\')]
    [Arguments('*')]
    public async Task EscapesOnlyWhatTheFileSystemRejects(char character)
    {
        var rejected = Path.GetInvalidFileNameChars().Contains(character);

        var forFile = Etag.FromHeader($"\"a{character}b\"").ForFile;

        await Assert.That(forFile == $"Sa{character}b").IsEqualTo(!rejected);
    }

    // 255 is the longest file name allowed, and {hash}_{date}_ and .json take 64
    [Test]
    [Arguments(100, true)]
    [Arguments(190, true)]
    [Arguments(191, false)]
    [Arguments(192, false)]
    [Arguments(1000, false)]
    public async Task Long_IsCached(int length, bool fits)
    {
        var etag = $"\"{new string('a', length)}\"";
        await AssertLong(CachePath(), etag, fits);
    }

    [Test]
    public async Task Long_Escaped_IsCached()
    {
        // Fits until it is escaped
        var etag = $"\"{new string('/', 100)}\"";
        await AssertLong(CachePath(), etag, false);
    }

    // The variant in the file name takes another 17
    [Test]
    [Arguments(173, true)]
    [Arguments(174, false)]
    public async Task Long_WithVary_IsCached(int length, bool fits)
    {
        var etag = $"\"{new string('a', length)}\"";
        await AssertLong(CachePath(), etag, fits, "Accept-Language");
    }

    static async Task AssertLong(string path, string etag, bool fits, string? vary = null)
    {
        var server = new EtagServer(etag)
        {
            Vary = vary
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");
        await Assert.That(server.SentIfNoneMatch).HasSingleItem();

        Expire(path);
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content");

        // An ETag that does not fit in the file name is not sent, rather than sending a wrong one
        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, fits ? etag : null }, CollectionOrdering.Matching);
        await AssertSingleEntry(path);
    }

    static FilePair WriteEntry(string path, string name)
    {
        var pair = FilePair.FromContentFile(Path.Combine(path, $"{name}.bin"));
        File.WriteAllText(pair.Content, "stored");
        File.WriteAllText(pair.Meta, """{"ResponseHeaders":[],"ContentHeaders":[]}""");
        return pair;
    }

    static void Expire(string path) =>
        File.SetLastWriteTimeUtc(Directory.GetFiles(path, "*.bin").Single(), DateTime.UtcNow.AddDays(-1));

    static async Task AssertSingleEntry(string path)
    {
        var files = Directory.GetFiles(path);
        await Assert.That(files.Length).IsEqualTo(2);
        await Assert.That(files.Select(_ => Path.GetFileName(_)).All(_ => _.StartsWith(Hash.Compute(uri)))).IsTrue();
    }

    class EtagServer(string etag) :
        HttpMessageHandler
    {
        public string Etag { get; set; } = etag;
        public string? Vary { get; init; }
        public List<string?> SentIfNoneMatch { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel) =>
            Task.FromResult(Respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel) =>
            Respond(request);

        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            string? ifNoneMatch = null;
            if (request.Headers.TryGetValues("If-None-Match", out var values))
            {
                ifNoneMatch = string.Join(",", values);
            }

            SentIfNoneMatch.Add(ifNoneMatch);

            var response = new HttpResponseMessage(ifNoneMatch == Etag ? HttpStatusCode.NotModified : HttpStatusCode.OK)
            {
                Content = new StringContent(ifNoneMatch == Etag ? "" : "content")
            };
            response.Headers.TryAddWithoutValidation("ETag", Etag);
            if (Vary != null)
            {
                response.Headers.TryAddWithoutValidation("Vary", Vary);
            }

            response.Headers.CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            };
            return response;
        }
    }
}
