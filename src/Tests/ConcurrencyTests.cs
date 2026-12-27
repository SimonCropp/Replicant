// ReSharper disable ShortLivedHttpClient

// Requests for one URI that overlap. The overlap is forced by making the second request while the server answers
// the first, so the outcome does not depend on timing. Only ManyRequests relies on threads.
public class ConcurrencyTests
{
    static string uri = "http://example.com/concurrent";
    static ConcurrentQueue<string> errors = [];

    // How the caller reads what is in the cache
    public enum Read
    {
        Handler,
        Response,
        String,
        Bytes,
        Lines,
        Stream,
        ToStream,
        ToFile
    }

    [Before(Class)]
    public static void CollectErrors() =>
        HttpCache.LogError = _ => errors.Enqueue(_);

    [After(Class)]
    public static void StopCollectingErrors() =>
        HttpCache.LogError = _ =>
        {
        };

    [Test]
    [MatrixDataSource]
    public async Task ReplacedWhileRevalidating_IsStillReturned(
        [Matrix] Read read,
        [Matrix(false, true)] bool sync,
        [Matrix(false, true)] bool serverFails)
    {
        using var directory = new TempDirectory();
        var server = new Server();
        using var cache = new Cache(read, sync, directory, server, staleIfError: serverFails);
        server.Enqueue(() => Ok("v1"));
        await Assert.That(await cache.Get()).IsEqualTo("v1");

        server.Enqueue(async () =>
        {
            server.Enqueue(() => Ok("v2"));
            await Assert.That(await cache.Get()).IsEqualTo("v2");
            if (serverFails)
            {
                throw new HttpRequestException("The server is down");
            }

            return new(HttpStatusCode.NotModified);
        });
        await Assert.That(await cache.Get()).IsEqualTo("v1");
        await AssertOneEntry(directory);

        server.Enqueue(() => new(HttpStatusCode.NotModified));
        await Assert.That(await cache.Get()).IsEqualTo("v2");
        await AssertOneEntry(directory);
    }

    [Test]
    [MatrixDataSource]
    public async Task PurgedWhileRevalidating_IsStillReturned(
        [Matrix] Read read,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new Server();
        using var cache = new Cache(read, sync, directory, server);
        server.Enqueue(() => Ok("v1"));
        await Assert.That(await cache.Get()).IsEqualTo("v1");

        server.Enqueue(() =>
        {
            cache.Purge();
            return new(HttpStatusCode.NotModified);
        });
        await Assert.That(await cache.Get()).IsEqualTo("v1");
        await Assert.That(Directory.GetFiles(directory)).IsEmpty();
        await AssertNoErrors(directory);
    }

    // On Windows a file that is open can only be removed when whoever opened it allows that
    [Test]
    [MatrixDataSource]
    public async Task OpenResponse_DoesNotStopItsRemoval(
        [Matrix(Read.Handler, Read.Response, Read.Stream)] Read read,
        [Matrix(false, true)] bool sync,
        [Matrix(false, true)] bool sameFileName)
    {
        using var directory = new TempDirectory();
        var server = new Server();
        using var cache = new Cache(read, sync, directory, server);
        server.Enqueue(() => Ok("v1", sameFileName));
        server.Enqueue(() => Ok("v2", sameFileName));

        using (var open = await cache.Open())
        {
            await Assert.That(await cache.Get()).IsEqualTo("v2");
            await AssertOneEntry(directory);
            using var reader = new StreamReader(open);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("v1");
        }

        server.Enqueue(() => new(HttpStatusCode.NotModified));
        await Assert.That(await cache.Get()).IsEqualTo("v2");
        await AssertOneEntry(directory);
    }

    // The first request gets its response before the second, but takes longer to download it
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacedWhileDownloading_LeavesOneEntry(bool sync)
    {
        using var directory = new TempDirectory();
        var server = new Server();
        using var cache = new Cache(Read.Handler, sync, directory, server);
        server.Enqueue(() =>
        {
            var response = Ok("v1");
            response.Content = new StreamContent(new CallbackStream("v1", () =>
            {
                server.Enqueue(() => Ok("v2"));
                return cache.Get();
            }));
            return response;
        });

        await Assert.That(await cache.Get()).IsEqualTo("v1");
        await AssertOneEntry(directory);
    }

    // Older versions could lose the metadata of an entry. Without it the entry can't be used, and it was never removed.
    [Test]
    [MatrixDataSource]
    public async Task ContentWithoutMetadata_IsReplaced(
        [Matrix] Read read,
        [Matrix(false, true)] bool sync)
    {
        using var directory = new TempDirectory();
        var server = new Server();
        using var cache = new Cache(read, sync, directory, server);
        server.Enqueue(() => Ok("v1"));
        await Assert.That(await cache.Get()).IsEqualTo("v1");
        File.Delete(Directory.GetFiles(directory, "*.json").Single());

        server.Enqueue(() => Ok("v2"));
        await Assert.That(await cache.Get()).IsEqualTo("v2");
        await Assert.That(server.LastRequest!.Headers.IfNoneMatch).IsEmpty();
        await AssertOneEntry(directory);
    }

    [Test]
    [MatrixDataSource]
    public async Task ManyRequests(
        [Matrix(Read.Handler, Read.Response)] Read read,
        [Matrix(false, true)] bool sync,
        [Matrix(false, true)] bool sameFileName)
    {
        using var directory = new TempDirectory();
        var server = new ChangingServer(changeEvery: 10, sameFileName);
        using var cache = new Cache(read, sync, directory, server);

        // Get fails when the content and the headers are not from the same response
        var workers = Enumerable
            .Range(0, 8)
            .Select(_ => Task.Factory
                .StartNew(
                    async () =>
                    {
                        for (var i = 0; i < 10; i++)
                        {
                            await cache.Get();
                        }
                    },
                    TaskCreationOptions.LongRunning)
                .Unwrap());
        await Task.WhenAll(workers);

        await AssertOneEntry(directory);
    }

    static async Task AssertOneEntry(string directory)
    {
        var files = Directory.GetFiles(directory).Select(_ => Path.GetFileName(_)).ToList();
        await Assert.That(files.Count).IsEqualTo(2);
        await Assert.That(files.Select(_ => Path.GetExtension(_))).IsEquivalentTo([".bin", ".json"]);
        await Assert.That(files.Select(_ => Path.GetFileNameWithoutExtension(_)).Distinct()).HasSingleItem();
        await AssertNoErrors(directory);
    }

    // Other tests can log at the same time
    static async Task AssertNoErrors(string directory) =>
        await Assert.That(errors.Where(_ => _.Contains(directory))).IsEmpty();

    static HttpResponseMessage Ok(string version, bool sameFileName = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(version)
        };
        response.Headers.Add("X-Version", version);
        if (sameFileName)
        {
            // The file name is made from these, and there is no ETag to tell the responses apart
            response.Content.Headers.LastModified = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }
        else
        {
            response.Headers.ETag = new($"\"{version}\"");
        }

        return response;
    }

    class Cache :
        IDisposable
    {
        Read read;
        bool sync;
        bool staleIfError;
        HttpClient client;
        ReplicantHandler? handler;
        HttpCache? httpCache;

        public Cache(Read read, bool sync, string directory, HttpMessageHandler server, bool staleIfError = false)
        {
            this.read = read;
            this.sync = sync;
            this.staleIfError = staleIfError;
            if (read == Read.Handler)
            {
                handler = new(directory, server, staleIfError: staleIfError, alwaysRevalidate: true);
                client = new(handler);
                return;
            }

            client = new(server);
            httpCache = new(directory, client, alwaysRevalidate: true);
        }

        public void Purge()
        {
            handler?.Purge();
            httpCache?.Purge();
        }

        public async Task<string> Get()
        {
            switch (read)
            {
                case Read.Handler:
                case Read.Response:
                {
                    using var response = await GetResponse();
                    return await ReadResponse(response);
                }
                case Read.String:
                    return sync
                        ? httpCache!.String(uri, staleIfError)
                        : await httpCache!.StringAsync(uri, staleIfError);
                case Read.Bytes:
                    return Encoding.UTF8.GetString(sync
                        ? httpCache!.Bytes(uri, staleIfError)
                        : await httpCache!.BytesAsync(uri, staleIfError));
                case Read.Lines:
                    return sync
                        ? httpCache!.Lines(uri, staleIfError).Single()
                        : await httpCache!.LinesAsync(uri, staleIfError).SingleAsync();
                case Read.Stream:
                {
                    using var reader = new StreamReader(await Open());
                    return sync
                        // ReSharper disable once MethodHasAsyncOverload
                        ? reader.ReadToEnd()
                        : await reader.ReadToEndAsync();
                }
                case Read.ToStream:
                {
                    using var stream = new MemoryStream();
                    if (sync)
                    {
                        httpCache!.ToStream(uri, stream, staleIfError);
                    }
                    else
                    {
                        await httpCache!.ToStreamAsync(uri, stream, staleIfError);
                    }

                    return Encoding.UTF8.GetString(stream.ToArray());
                }
                case Read.ToFile:
                {
                    using var file = new TempFile();
                    if (sync)
                    {
                        httpCache!.ToFile(uri, file, staleIfError);
                    }
                    else
                    {
                        await httpCache!.ToFileAsync(uri, file, staleIfError);
                    }

                    return await File.ReadAllTextAsync(file);
                }
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        // Without reading it, so the file stays open
        public async Task<Stream> Open()
        {
            if (read == Read.Stream)
            {
                return sync
                    ? httpCache!.Stream(uri, staleIfError)
                    : await httpCache!.StreamAsync(uri, staleIfError);
            }

            var response = await GetResponse();
            return await response.Content.ReadAsStreamAsync();
        }

        async Task<HttpResponseMessage> GetResponse()
        {
            if (read == Read.Response)
            {
                return sync
                    ? await httpCache!.Response(uri, staleIfError)
                    : await httpCache!.ResponseAsync(uri, staleIfError);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            return sync
                ? client.Send(request, HttpCompletionOption.ResponseHeadersRead)
                : await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }

        static async Task<string> ReadResponse(HttpResponseMessage response)
        {
            var content = await response.Content.ReadAsStringAsync();
            await Assert.That(response.Headers.GetValues("X-Version").Single()).IsEqualTo(content);
            return content;
        }

        public void Dispose()
        {
            httpCache?.Dispose();
            client.Dispose();
        }
    }

    // Answers each request with the next of the queued responses
    class Server :
        HttpMessageHandler
    {
        ConcurrentQueue<Func<Task<HttpResponseMessage>>> responses = [];

        public HttpRequestMessage? LastRequest { get; private set; }

        public void Enqueue(Func<HttpResponseMessage> response) =>
            responses.Enqueue(() => Task.FromResult(response()));

        public void Enqueue(Func<Task<HttpResponseMessage>> response) =>
            responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel)
        {
            LastRequest = request;
            if (responses.TryDequeue(out var response))
            {
                return response();
            }

            throw new("Unexpected request");
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel) =>
            SendAsync(request, cancel).GetAwaiter().GetResult();
    }

    class ChangingServer(int changeEvery, bool sameFileName) :
        HttpMessageHandler
    {
        int count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Cancel cancel) =>
            Task.FromResult(Send(request, cancel));

        protected override HttpResponseMessage Send(HttpRequestMessage request, Cancel cancel)
        {
            var version = (Interlocked.Increment(ref count) - 1) / changeEvery;
            // Of different lengths, so that mixing two responses is noticed
            var response = Ok($"v{new string('0', version % 7)}{version}", sameFileName);
            if (response.Headers.ETag is { } etag &&
                request.Headers.IfNoneMatch.Contains(etag))
            {
                response.Dispose();
                return new(HttpStatusCode.NotModified);
            }

            return response;
        }
    }

    // Calls back once, when the content is first read
    class CallbackStream(string content, Func<Task> callback) :
        MemoryStream(Encoding.UTF8.GetBytes(content))
    {
        bool called;

        public override int Read(byte[] buffer, int offset, int count)
        {
            Call().GetAwaiter().GetResult();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Call().GetAwaiter().GetResult();
            return base.Read(buffer);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, Cancel cancel)
        {
            await Call();
            return base.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, Cancel cancel = default)
        {
            await Call();
            return base.Read(buffer.Span);
        }

        public override void CopyTo(Stream destination, int bufferSize)
        {
            Call().GetAwaiter().GetResult();
            base.CopyTo(destination, bufferSize);
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, Cancel cancel)
        {
            await Call();
            await base.CopyToAsync(destination, bufferSize, cancel);
        }

        Task Call()
        {
            if (called)
            {
                return Task.CompletedTask;
            }

            called = true;
            return callback();
        }
    }
}
