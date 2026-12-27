# <img src="/src/icon.png" height="30px"> Replicant

[![Build status](https://github.com/SimonCropp/Replicant/actions/workflows/build.yml/badge.svg)](https://github.com/SimonCropp/Replicant/actions/workflows/build.yml)
[![NuGet Status](https://img.shields.io/nuget/v/Replicant.svg)](https://www.nuget.org/packages/Replicant/)

A wrapper for HttpClient that caches to disk. Cached files, over the max specified, are deleted based on the last access times.

**See [Milestones](../../milestones?state=closed) for release notes.**

Headers/Responses respected in caching decisions:

 * [Expires](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Expires)
 * [Cache-Control max-age](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Cache-Control#expiration)
 * [Cache-Control no-store](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Cache-Control#cacheability)
 * [Cache-Control no-cache](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Cache-Control#cacheability)
 * [Last-Modified](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Last-Modified)
 * [ETag](https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/ETag)


## NuGet package

https://nuget.org/packages/Replicant/


## Usage


### Default instance

There is a default static instance:

<!-- snippet: DefaultInstance -->
<a id='snippet-DefaultInstance'></a>
```cs
var content = await HttpCache.Default.DownloadAsync("https://httpbin.org/status/200");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L87-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-DefaultInstance' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This caches to `{Temp}/Replicant`.


### Construction

An instance of HttpCache should be long running.

<!-- snippet: Construction -->
<a id='snippet-Construction'></a>
```cs
var httpCache = new HttpCache(
    cacheDirectory,
    // omit for default new HttpClient()
    new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    },
    // omit for the default of 1000
    maxEntries: 10000);

// Dispose when finished
await httpCache.DisposeAsync();
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L25-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-Construction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Dependency injection

Add HttpCache as a singleton when using dependency injection.

<!-- snippet: DependencyInjection -->
<a id='snippet-DependencyInjection'></a>
```cs
var services = new ServiceCollection();
services.AddSingleton(_ => new HttpCache(cacheDirectory));

using var provider = services.BuildServiceProvider();
var httpCache = provider.GetRequiredService<HttpCache>();
await Assert.That(httpCache).IsNotNull();
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L48-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-DependencyInjection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using HttpClient with [HttpClientFactory](https://docs.microsoft.com/en-us/dotnet/architecture/microservices/implement-resilient-applications/use-httpclientfactory-to-implement-resilient-http-requests).

<!-- snippet: DependencyInjectionWithHttpFactory -->
<a id='snippet-DependencyInjectionWithHttpFactory'></a>
```cs
var services = new ServiceCollection();
services.AddHttpClient();
services.AddSingleton(_ =>
{
    var clientFactory = _.GetRequiredService<IHttpClientFactory>();
    return new HttpCache(cacheDirectory, clientFactory.CreateClient);
});

using var provider = services.BuildServiceProvider();
var httpCache = provider.GetRequiredService<HttpCache>();
await Assert.That(httpCache).IsNotNull();
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L65-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-DependencyInjectionWithHttpFactory' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### DelegatingHandler

ReplicantHandler can be used as a DelegatingHandler in the HttpClient pipeline:

<!-- snippet: ReplicantHandlerUsage -->
<a id='snippet-ReplicantHandlerUsage'></a>
```cs
var handler = new ReplicantHandler(cacheDirectory)
{
    InnerHandler = new HttpClientHandler()
};
using var client = new HttpClient(handler);
var response = await client.GetAsync("https://example.com");
```
<sup><a href='/src/Tests/CachingHandlerTests.cs#L24-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-ReplicantHandlerUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


#### Non-success responses

`ReplicantHandler` behaves like a standard `DelegatingHandler`: a non-success response (e.g. 401, 403, 429, 500) is returned to the caller rather than thrown, so headers such as `Retry-After`, `X-RateLimit-*`, and `WWW-Authenticate` can be read. Non-success responses are not cached (except 404 when `cache404` is enabled). If revalidation of a cached entry gets a non-success response, the cached entry is kept, and the response is returned unless `staleIfError` is enabled, in which case the cached content is returned instead.

`HttpCache` still throws `HttpRequestException` for non-success responses.


#### QUERY requests

`ReplicantHandler` caches responses to [QUERY](https://www.rfc-editor.org/rfc/rfc10008) requests, in addition to `GET` and `HEAD`. All options (`staleIfError`, `cache404`, `maxRetries`, `minFreshness`, and `alwaysRevalidate`) apply to them.

<!-- snippet: QueryUsage -->
<a id='snippet-QueryUsage'></a>
```cs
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
```
<sup><a href='/src/Tests/QueryTests.cs#L23-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-QueryUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

 * A cached response is used only when the URI, the content, and the `Content-Type`, `Content-Encoding`, and `Content-Language` headers are all the same. Content is compared byte for byte, so the same JSON with different whitespace is a different query.
 * Each distinct query is a separate entry, and counts toward `maxEntries`.
 * The request content is buffered in memory before it is sent, since it is part of the cache key.
 * A `GET` with content is also cached per content.
 * `HttpCache` has no methods for `QUERY`, but the request can be made one: see [Customizing HttpRequestMessage](#customizing-httprequestmessage).


### DelegatingHandler with HttpClientFactory

ReplicantHandler integrates with [HttpClientFactory](https://docs.microsoft.com/en-us/dotnet/architecture/microservices/implement-resilient-applications/use-httpclientfactory-to-implement-resilient-http-requests) using `AddHttpMessageHandler`:

<!-- snippet: HttpClientFactoryUsage -->
<a id='snippet-HttpClientFactoryUsage'></a>
```cs
var services = new ServiceCollection();
services.AddHttpClient("CachedClient")
    .AddHttpMessageHandler(() => new ReplicantHandler(cacheDirectory));
```
<sup><a href='/src/Tests/CachingHandlerTests.cs#L38-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-HttpClientFactoryUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To share a single cache (and purge timer) across multiple named clients, register a `ReplicantCache` as a singleton:

<!-- snippet: HttpClientFactorySharedCacheUsage -->
<a id='snippet-HttpClientFactorySharedCacheUsage'></a>
```cs
var services = new ServiceCollection();
services.AddReplicantCache(cacheDirectory);
services.AddHttpClient("CachedClient")
    .AddReplicantCaching();
```
<sup><a href='/src/Tests/CachingHandlerTests.cs#L49-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-HttpClientFactorySharedCacheUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Composing with Microsoft.Extensions.Http.Resilience

`ReplicantHandler` is a standard `DelegatingHandler`, so it composes with the [Microsoft.Extensions.Http.Resilience](https://www.nuget.org/packages/Microsoft.Extensions.Http.Resilience) package (retry / circuit-breaker / timeout strategies built on Polly).

> **Do you actually need it?** Replicant already ships with built-in retry-with-exponential-backoff via the `maxRetries` parameter on both `HttpCache` and `ReplicantHandler` — see [Retry on transient failure](#retry-on-transient-failure). If retries on transient 5xx / 408 / network exceptions are all you need, use that and skip the extra dependency. Reach for `Microsoft.Extensions.Http.Resilience` when you also want circuit-breaking, timeouts, hedging, rate limiting, or fine-grained control over which responses are retried.

Always place the cache **outside** the resilience pipeline:

 * Cache hits short-circuit immediately and never consume retry attempts, the timeout budget, or circuit-breaker throughput
 * The circuit breaker only observes real upstream failures — cache hits would otherwise look like an artificially healthy server and mask outages
 * Retries and timeouts only wrap the actual network call (or conditional GET during revalidation)

So the handler chain is: `ReplicantHandler` → `ResilienceHandler` → primary HTTP handler.


#### With HttpClientFactory

`IHttpClientBuilder` invokes message handlers in registration order, so the **first** registered handler is the outermost. Register `AddReplicantCaching` first, then the resilience handler:

<!-- snippet: HttpClientFactoryWithResilienceUsage -->
<a id='snippet-HttpClientFactoryWithResilienceUsage'></a>
```cs
var services = new ServiceCollection();
services.AddReplicantCache(cacheDirectory);
services.AddHttpClient("api", _ => _.BaseAddress = new("https://example.com"))
    // Register the cache FIRST so it sits OUTERMOST in the pipeline.
    // Cache hits short-circuit immediately and never consume retry,
    // timeout, or circuit-breaker budget.
    .AddReplicantCaching(staleIfError: true)
    // Resilience pipeline sits INSIDE the cache, so it only wraps
    // actual upstream calls (and conditional GETs during revalidation).
    .AddResilienceHandler(
        "api-pipeline",
        builder => builder
            .AddRetry(
                new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
            })
            .AddCircuitBreaker(
                new HttpCircuitBreakerStrategyOptions
            {
                SamplingDuration = TimeSpan.FromSeconds(10),
                FailureRatio = 0.5,
                MinimumThroughput = 10,
                BreakDuration = TimeSpan.FromSeconds(30),
            })
            .AddTimeout(TimeSpan.FromSeconds(10)));
```
<sup><a href='/src/Tests/ResilienceTests.cs#L26-L58' title='Snippet source file'>snippet source</a> | <a href='#snippet-HttpClientFactoryWithResilienceUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A shared singleton `ReplicantCache` matters here because `HttpClientFactory` recycles handler instances periodically — without it, a fresh `CacheStore` would be created against the same directory each rotation and throw.


#### Manual construction

For code that builds an `HttpClient` by hand, wrap a resilience pipeline in `ResilienceHandler` (from `Microsoft.Extensions.Http.Resilience`) and pass it as the inner handler to `ReplicantHandler`:

<!-- snippet: ManualResilienceUsage -->
<a id='snippet-ManualResilienceUsage'></a>
```cs
var pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
    .AddRetry(
        new()
        {
            MaxRetryAttempts = 3,
            Delay = TimeSpan.FromSeconds(1),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<HttpRequestException>()
                .HandleResult(_ => _.StatusCode >= HttpStatusCode.InternalServerError)
                .HandleResult(_ => _.StatusCode == HttpStatusCode.TooManyRequests)
        })
    .AddCircuitBreaker(
        new()
        {
            SamplingDuration = TimeSpan.FromSeconds(10),
            FailureRatio = 0.5,
            MinimumThroughput = 10,
            BreakDuration = TimeSpan.FromSeconds(30),
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<HttpRequestException>()
                .HandleResult(_ => _.StatusCode >= HttpStatusCode.InternalServerError)
        })
    .AddTimeout(TimeSpan.FromSeconds(10))
    .Build();

// Resilience handler wraps the primary HTTP handler...
var resilienceHandler = new ResilienceHandler(pipeline)
{
    InnerHandler = new SocketsHttpHandler()
};

// ...and the cache wraps the resilience handler. Cache hits never
// touch the resilience pipeline.
var cachingHandler = new ReplicantHandler(
    cacheDirectory,
    innerHandler: resilienceHandler,
    staleIfError: true);

using var httpClient = new HttpClient(cachingHandler);

var response = await httpClient.GetAsync(
    "https://example.com/api/data",
    cancel);
response.EnsureSuccessStatusCode();
```
<sup><a href='/src/Tests/ResilienceTests.cs#L63-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-ManualResilienceUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


#### Notes

 * `staleIfError: true` pairs naturally with the circuit breaker — when the breaker is open and `BrokenCircuitException` bubbles up, Replicant can serve the last successful response rather than failing outright.
 * `ReplicantHandler` has its own `maxRetries` parameter. Leave it at the default of `0` when retries are delegated to the resilience pipeline, to avoid double-retry.
 * Only `GET`, `HEAD`, and `QUERY` go through the cache path; other verbs bypass `ReplicantHandler` and hit the resilience pipeline directly.


### HybridCache support

Replicant can serve as a disk-based L2 cache for [HybridCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/hybrid). Register `ReplicantDistributedCache` as the `IDistributedCache` backend, and HybridCache will automatically use it for its L2 layer (with in-memory L1 handled by HybridCache itself):

<!-- snippet: DistributedCacheUsage -->
<a id='snippet-DistributedCacheUsage'></a>
```cs
var services = new ServiceCollection();
services.AddReplicantDistributedCache(cacheDirectory);
services.AddHybridCache();
```
<sup><a href='/src/Tests/DistributedCacheTests.cs#L23-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-DistributedCacheUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Single cache per directory

Only one cache instance (`HttpCache`, `ReplicantCache`, or `ReplicantHandler` with its own directory) can exist per cache directory at any time. Creating a second instance for the same directory will throw an `InvalidOperationException`. This prevents multiple purge timers from running against the same files.

To share a cache across multiple handlers or consumers, use a single `ReplicantCache` instance (see above).


### Get a string

<!-- snippet: string -->
<a id='snippet-string'></a>
```cs
var content = await httpCache.StringAsync("https://httpbin.org/json");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L293-L297' title='Snippet source file'>snippet source</a> | <a href='#snippet-string' title='Start of snippet'>anchor</a></sup>
<a id='snippet-string-1'></a>
```cs
var lines = new List<string>();
await foreach (var line in httpCache.LinesAsync("https://httpbin.org/json"))
{
    lines.Add(line);
}
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L308-L316' title='Snippet source file'>snippet source</a> | <a href='#snippet-string-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Get bytes

<!-- snippet: bytes -->
<a id='snippet-bytes'></a>
```cs
var bytes = await httpCache.BytesAsync("https://httpbin.org/json");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L327-L331' title='Snippet source file'>snippet source</a> | <a href='#snippet-bytes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Get a stream

<!-- snippet: stream -->
<a id='snippet-stream'></a>
```cs
using var stream = await httpCache.StreamAsync("https://httpbin.org/json");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L342-L346' title='Snippet source file'>snippet source</a> | <a href='#snippet-stream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Download to a file

<!-- snippet: ToFile -->
<a id='snippet-ToFile'></a>
```cs
await httpCache.ToFileAsync("https://httpbin.org/json", targetFile);
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L359-L363' title='Snippet source file'>snippet source</a> | <a href='#snippet-ToFile' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Download to a stream

<!-- snippet: ToStream -->
<a id='snippet-ToStream'></a>
```cs
await httpCache.ToStreamAsync("https://httpbin.org/json", targetStream);
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L380-L384' title='Snippet source file'>snippet source</a> | <a href='#snippet-ToStream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Manually add an item to the cache

<!-- snippet: AddItem -->
<a id='snippet-AddItem'></a>
```cs
using var response = new HttpResponseMessage(HttpStatusCode.OK)
{
    Content = new StringContent("the content")
};
await httpCache.AddItemAsync(uri, response);
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L445-L453' title='Snippet source file'>snippet source</a> | <a href='#snippet-AddItem' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Use stale item on error

If an error occurs when re-validating a potentially stale item, then the cached item can be used as a fallback.

<!-- snippet: staleIfError -->
<a id='snippet-staleIfError'></a>
```cs
var content = httpCache.StringAsync(uri, staleIfError: true);
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L529-L533' title='Snippet source file'>snippet source</a> | <a href='#snippet-staleIfError' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Cache 404 responses

By default, 404 responses are not cached. `HttpCache` throws an exception for them; `ReplicantHandler` returns the response (see [Non-success responses](#non-success-responses)). Set `cache404: true` on the constructor to cache 404 Not Found responses to disk, avoiding repeated requests for resources known to be missing. The original 404 status code is preserved in the cached metadata.

<!-- snippet: cache404 -->
<a id='snippet-cache404'></a>
```cs
await using var cache = new HttpCache(cacheDirectory, cache404: true);
var content = await cache.StringAsync(uri);
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L544-L549' title='Snippet source file'>snippet source</a> | <a href='#snippet-cache404' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Retry on transient failure

Transient HTTP failures and network exceptions are automatically retried with exponential backoff when `maxRetries` is set. This works with both `HttpCache` and `ReplicantHandler`.

Retried status codes:

 * `408` Request Timeout
 * `500` Internal Server Error
 * `502` Bad Gateway
 * `503` Service Unavailable
 * `504` Gateway Timeout

<!-- snippet: RetryHttpCacheUsage -->
<a id='snippet-RetryHttpCacheUsage'></a>
```cs
using var httpCache = new HttpCache(cacheDirectory, maxRetries: 3);
var content = await httpCache.StringAsync("https://example.com");
```
<sup><a href='/src/Tests/RetryTests.cs#L21-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-RetryHttpCacheUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: RetryHandlerUsage -->
<a id='snippet-RetryHandlerUsage'></a>
```cs
var handler = new ReplicantHandler(cacheDirectory, maxRetries: 3)
{
    InnerHandler = new HttpClientHandler()
};
using var client = new HttpClient(handler);
var response = await client.GetAsync("https://example.com");
```
<sup><a href='/src/Tests/RetryTests.cs#L31-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-RetryHandlerUsage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Retries use exponential backoff (200ms, 400ms, 800ms, ...). When combined with `staleIfError`, retries are attempted first; if all retries are exhausted, stale cached content is returned as a fallback.


### Minimum freshness

By default, cached entries are revalidated when their expiry has passed (see [How expiry is determined](#how-expiry-is-determined)). Entries with no expiry information, `Cache-Control: no-cache`, or a past or invalid `Expires` are revalidated on every use.

For servers that set short expiry times on content that rarely or never changes (e.g. symbol servers, package registries), set `minFreshness` to override the server's expiry and keep cached entries fresh for a minimum duration. This avoids unnecessary conditional GET round-trips for immutable content. This is a client-side form of [heuristic freshness](https://httpwg.org/specs/rfc9111.html#heuristic.freshness) — useful when the server doesn't send [`Cache-Control: immutable`](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Cache-Control#immutable) or long-lived expiry headers. The option is available on `HttpCache`, `ReplicantHandler`, and `AddReplicantCaching`.

<!-- snippet: MinFreshness -->
<a id='snippet-MinFreshness'></a>
```cs
await using var cache = new HttpCache(
    cacheDirectory,
    minFreshness: TimeSpan.FromHours(1));
var content = await cache.StringAsync("https://httpbin.org/json");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L559-L566' title='Snippet source file'>snippet source</a> | <a href='#snippet-MinFreshness' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Always revalidate

For polling clients that must see changes as soon as the server has them, set `alwaysRevalidate: true`. Every use sends a conditional request (`If-None-Match` / `If-Modified-Since`), ignoring freshness from `Expires`, `max-age`, heuristic freshness, and `minFreshness`. Unchanged content still costs only a `304 Not Modified`. The option is available on `HttpCache`, `ReplicantHandler`, and `AddReplicantCaching`.

<!-- snippet: AlwaysRevalidate -->
<a id='snippet-AlwaysRevalidate'></a>
```cs
using var handler = new ReplicantHandler(
    cacheDirectory,
    server,
    alwaysRevalidate: true);
```
<sup><a href='/src/Tests/RevalidationTests.cs#L203-L210' title='Snippet source file'>snippet source</a> | <a href='#snippet-AlwaysRevalidate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Vary

A server can send different responses for the same URI, for example JSON or HTML depending on the `Accept` header of the request. It then names that header in the [Vary](https://www.rfc-editor.org/rfc/rfc9111#section-4.1) header of the response. `HttpCache` and `ReplicantHandler` cache such responses separately, and use one only when every header it names has the same value in both requests. A missing header only matches a missing header.

 * Values are compared as they are written, so `en, de` and `de, en` are different.
 * Request header values are not written to disk, since they can be secrets. Only a hash of them is, as part of the cache filename.
 * Each distinct set of values is a separate entry, and counts toward `maxEntries`. A server that varies on `Cookie` or `User-Agent` can cause many entries for one URI.
 * A response with `Vary: *` is revalidated on every use, whatever `minFreshness` is, and `staleIfError` does not apply to it. It is not cached if it has no `ETag`.
 * If a server only sends `Vary` for some requests, a response without it is used when no other response matches.
 * An item that is [added manually](#manually-add-an-item-to-the-cache) is used for every `GET` of its URI, whatever the headers, and replaces all the responses cached for it.
 * Only headers that are known before the request is sent are compared. `HttpCache` includes the `DefaultRequestHeaders` of the `HttpClient`. Headers added later are not seen, such as cookies from a `CookieContainer`, credentials and `Accept-Encoding` added by `HttpClientHandler`, and headers added by handlers inside `ReplicantHandler`.
 * With a `clientFunc`, `HttpCache` calls it when a cached response for the URI varies, even if that response is then used, since the default headers are needed.

Entries cached by versions that ignored `Vary` do not record which request they were for. They are used for every request until they expire, and are then downloaded again.


### Customizing HttpRequestMessage

The HttpRequestMessage used can be customized using a callback.

 * The HTTP method and the content are part of the cache key, so requests that differ in either are cached separately. So are the `Content-Type`, `Content-Encoding`, and `Content-Language` of any content. Other request headers only matter when the response names them in [Vary](#vary).
 * The callback runs on every call, including when the response comes from the cache, and again for each retry.
 * The request and its content are disposed after use, so the callback must create new content each time it runs.

<!-- snippet: ModifyRequest -->
<a id='snippet-ModifyRequest'></a>
```cs
var content = await httpCache.StringAsync(
    uri,
    modifyRequest: message =>
    {
        message.Headers.Add("Key1", "Value1");
        message.Headers.Add("Key2", "Value2");
    });
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L396-L406' title='Snippet source file'>snippet source</a> | <a href='#snippet-ModifyRequest' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Full HttpResponseMessage

An instance of the HttpResponseMessage can be created from a cached item:

<!-- snippet: FullHttpResponseMessage -->
<a id='snippet-FullHttpResponseMessage'></a>
```cs
using var response = await httpCache.ResponseAsync("https://httpbin.org/status/200");
```
<sup><a href='/src/Tests/HttpCacheTests.cs#L193-L197' title='Snippet source file'>snippet source</a> | <a href='#snippet-FullHttpResponseMessage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Architecture

```mermaid
graph TD
    IHttpCache["IHttpCache<br/>(interface)"]
    HttpCache["HttpCache<br/>implements IHttpCache"]
    ReplicantHandler["ReplicantHandler<br/>extends DelegatingHandler"]
    ReplicantCache["ReplicantCache"]
    CacheSession["CacheSession"]
    CacheStore["CacheStore"]
    FilePair["FilePair<br/>(struct)"]
    Timestamp["Timestamp<br/>(struct)"]
    MetaData["MetaData"]
    Result["Result<br/>(struct)"]
    DeriveCacheStatus["DeriveCacheStatus"]
    CacheStatus["CacheStatus<br/>(enum)"]
    ReplicantDistributedCache["ReplicantDistributedCache<br/>implements IDistributedCache"]
    HybridCache["HybridCache<br/>(L1 memory + L2 disk)"]

    HttpCache -->|implements| IHttpCache
    HttpCache -->|owns| CacheStore
    HttpCache -->|creates per call| CacheSession
    HttpCache -->|returns| Result
    ReplicantHandler -->|owns or references| CacheSession
    ReplicantHandler -->|can share| ReplicantCache
    ReplicantCache -->|owns| CacheStore
    CacheSession -->|uses| CacheStore
    CacheSession -->|uses| DeriveCacheStatus
    DeriveCacheStatus -->|returns| CacheStatus
    CacheStore -->|manages| FilePair
    CacheStore -->|uses| Timestamp
    CacheStore -->|serializes| MetaData
    Result -->|holds| FilePair
    Timestamp -->|encodes| FilePair
    HybridCache -->|L2 backend| ReplicantDistributedCache
```

`HttpCache` is the standalone API that owns an `HttpClient`. `ReplicantHandler` is a `DelegatingHandler` that plugs into an existing `HttpClient` pipeline. Both delegate to `CacheSession` which orchestrates the cache protocol using `CacheStore` for disk I/O. When multiple handlers need to share a cache, a single `ReplicantCache` is registered as a singleton. `ReplicantDistributedCache` implements `IDistributedCache` for use as a disk-based L2 backend with `HybridCache`.


## Cache decision flow

```mermaid
graph TD
    Request[Incoming HTTP Request]
    IsCacheableMethod{GET, HEAD<br/>or QUERY?}
    Passthrough[Pass through to server]
    CacheExists{Cached file exists<br/>for method, URI, content,<br/>and headers in Vary?}
    SendNew[Send request to server]
    IsSuccess{Response 2xx?}
    Is404{HTTP 404?}
    IsCache404{cache404<br/>enabled?}
    ThrowException["Throw exception (HttpCache)<br/>Return response (ReplicantHandler)"]
    IsNoStoreNew{"Cache-Control: no-store,<br/>or Vary: *<br/>without ETag?"}
    ReturnDirect[Return response directly<br/>nothing cached]
    Store[Store response to disk]
    ReturnCached[Return content from cache]
    IsExpired{Expired?<br/>file last-write-time<br/>vs now<br/>no expiry = expired}
    CacheHit[Cache hit<br/>return cached content]
    SendConditional["Send conditional request<br/>If-Modified-Since: {last-modified}<br/>If-None-Match: {etag}"]
    IsNetworkError{Network error?}
    IsStaleIfError{"staleIfError enabled,<br/>and not Vary: *?"}
    ReturnStale[Return stale<br/>cached content]
    IsNoStore{"Cache-Control: no-store,<br/>or Vary: *<br/>without ETag?"}
    IsNoCache{Cache-Control:<br/>no-cache?}
    StoreRevalidate[Store response<br/>always revalidate next time]
    IsNotModified{HTTP 304<br/>Not Modified?}
    RefreshExpiry[Refresh expiry from<br/>stored and 304 headers]
    IsAlwaysRevalidate{"alwaysRevalidate enabled,<br/>or Vary: *?"}
    IsSuccessRevalidate{HTTP 2xx?}
    Is404Revalidate{HTTP 404?}
    IsCache404Revalidate{cache404<br/>enabled?}
    IsStaleIfErrorRevalidate{"staleIfError enabled,<br/>and not Vary: *?"}

    Request --> IsCacheableMethod
    IsCacheableMethod -->|No| Passthrough
    IsCacheableMethod -->|Yes| CacheExists
    CacheExists -->|No| SendNew
    SendNew --> IsSuccess
    IsSuccess -->|No| Is404
    Is404 -->|Yes| IsCache404
    IsCache404 -->|Yes| Store
    IsCache404 -->|No| ThrowException
    Is404 -->|No| ThrowException
    IsSuccess -->|Yes| IsNoStoreNew
    IsNoStoreNew -->|Yes| ReturnDirect
    IsNoStoreNew -->|No| Store
    Store --> ReturnCached
    CacheExists -->|Yes| IsAlwaysRevalidate
    IsAlwaysRevalidate -->|Yes| SendConditional
    IsAlwaysRevalidate -->|No| IsExpired
    IsExpired -->|Not expired| CacheHit
    IsExpired -->|Expired| IsMinFresh
    IsMinFresh{minFreshness set<br/>and entry stored<br/>within window?}
    IsMinFresh -->|Yes| CacheHit
    IsMinFresh -->|No| SendConditional
    SendConditional --> IsNetworkError
    IsNetworkError -->|Yes| IsStaleIfError
    IsStaleIfError -->|Yes| ReturnStale
    IsStaleIfError -->|No| ThrowException
    IsNetworkError -->|No| IsNotModified
    IsNotModified -->|Yes| RefreshExpiry
    RefreshExpiry --> CacheHit
    IsNotModified -->|No| IsSuccessRevalidate
    IsSuccessRevalidate -->|Yes| IsNoStore
    IsSuccessRevalidate -->|No| Is404Revalidate
    Is404Revalidate -->|Yes| IsCache404Revalidate
    IsCache404Revalidate -->|Yes| IsNoStore
    IsCache404Revalidate -->|No| IsStaleIfErrorRevalidate
    Is404Revalidate -->|No| IsStaleIfErrorRevalidate
    IsStaleIfErrorRevalidate -->|Yes| ReturnStale
    IsStaleIfErrorRevalidate -->|No| ThrowException
    IsNoStore -->|Yes| ReturnDirect
    IsNoStore -->|No| IsNoCache
    IsNoCache -->|Yes| StoreRevalidate
    StoreRevalidate --> ReturnCached
    IsNoCache -->|No| Store
```

### How expiry is determined

When storing a response, the cache expiry is derived from response headers in this order:

 1. `Cache-Control: no-cache` — already expired (revalidate on every use)
 2. `Cache-Control: max-age` — expiry = now + max-age. Takes precedence over `Expires`, as [RFC 9111](https://httpwg.org/specs/rfc9111.html#calculating.freshness.lifetime) requires
 3. `Expires` header — used as the absolute expiry time. An invalid value (e.g. `-1` or `0`) means already expired
 4. `Last-Modified` header — [heuristic freshness](https://httpwg.org/specs/rfc9111.html#heuristic.freshness): expiry = now + 10% of the time since Last-Modified, capped at one day
 5. None of the above — no expiry information (revalidate on every use)

The expiry is persisted as the cached file's **last-write-time** in the filesystem. "No expiry information" and "already expired" are stored as distinct dates, and both revalidate.

Responses for the same URI are cached separately for each HTTP method, for each distinct request content, and for each distinct set of values of the request headers that the response names in [Vary](#vary). When a response is stored, any previously cached entries for the same request are removed, so revalidation always uses the latest `ETag` and `Last-Modified`.

### Conditional request headers

When a cached entry has expired, a conditional request is sent with:

 * `If-Modified-Since` — from the `Last-Modified` value stored in the cache filename
 * `If-None-Match` — from the `ETag` value stored in the cache filename (if present). An `ETag` that makes the filename too long for the file system is not stored, so only `If-Modified-Since` is sent

If the server responds `304 Not Modified`, the cached content is reused without re-downloading. The 304 [freshens](https://httpwg.org/specs/rfc9111.html#freshening.responses) the cached entry: its expiry is recomputed, using the order above, from the stored response headers updated with any the 304 carries. So a 304 with `max-age`, or a stored response with `max-age`, makes the entry fresh again, while a stored `Expires` in the past leaves it expired. So does a 304 whose `Vary` names a header that the stored `Vary` does not.

These headers are not sent when a 304 could not show that the cached entry is right for the request. That is when the entry has a `Vary` header but does not record which request it was for, or has `Vary: *` but no `ETag`. The response is then downloaded again.


## Icon

[Cyborg](https://thenounproject.com/term/cyborg/689871/) designed by [Symbolon](https://thenounproject.com/symbolon/) from [The Noun Project](https://thenounproject.com).
