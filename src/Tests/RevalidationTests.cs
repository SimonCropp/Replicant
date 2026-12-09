// ReSharper disable ShortLivedHttpClient

public class RevalidationTests
{
    static string root = Path.Combine(Path.GetTempPath(), "ReplicantRevalidationTests");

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

    [Test]
    public async Task ChangedEtag_ReplacesSupersededEntry()
    {
        var path = CachePath();
        var server = new FakeServer("W/\"l1\"", "content1")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.Zero,
                Private = true,
                MustRevalidate = true
            }
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/changed-etag";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content1");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content1");

        server.Etag = "W/\"l2\"";
        server.Content = "content2";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content2");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content2");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("content2");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "W/\"l1\"", "W/\"l1\"", "W/\"l2\"", "W/\"l2\"" }, CollectionOrdering.Matching);
        await Assert.That(server.Statuses)
            .IsEquivalentTo(
                new[] { HttpStatusCode.OK, HttpStatusCode.NotModified, HttpStatusCode.OK, HttpStatusCode.NotModified, HttpStatusCode.NotModified },
                CollectionOrdering.Matching);
        await Assert.That(Directory.GetFiles(path, "*.bin")).HasSingleItem();
        await Assert.That(Directory.GetFiles(path, "*.json")).HasSingleItem();
    }

    [Test]
    public async Task EtagWithoutExpiry_Revalidates()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one");
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/etag-no-expiry";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("two");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"", "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NoCache_RevalidatesEveryUse()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                NoCache = true
            }
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/no-cache";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        // 304 carries no-cache too, and must not replace the cached content
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("two");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"", "\"v1\"", "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("-1")]
    [Arguments("0")]
    public async Task InvalidExpires_IsParsedAsMinValue(string value)
    {
        using var content = new StringContent("");
        content.Headers.TryAddWithoutValidation("Expires", value);
        await Assert.That(content.Headers.Expires).IsEqualTo(DateTimeOffset.MinValue);
    }

    [Test]
    [Arguments("-1", false)]
    [Arguments("0", false)]
    [Arguments("-1", true)]
    public async Task InvalidExpires_Revalidates(string expires, bool noCache)
    {
        var path = CachePath($"InvalidExpires_{expires}_{noCache}");
        var server = new FakeServer("\"v1\"", "one")
        {
            Expires = expires
        };
        if (noCache)
        {
            server.CacheControl = new()
            {
                NoCache = true
            };
        }

        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/invalid-expires";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("two");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NoExpiry_WithLastModified_UsesHeuristicFreshness()
    {
        var path = CachePath();
        var server = new FakeServer(null, "one")
        {
            LastModified = DateTimeOffset.UtcNow.AddDays(-5)
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/heuristic";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        server.Content = "two";
        // 10% of 5 days = 12 hours, so still fresh
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        await Assert.That(server.SentIfNoneMatch).HasSingleItem();

        var expiry = Timestamp.FromPath(Directory.GetFiles(path, "*.bin").Single()).Expiry!.Value;
        var expected = DateTimeOffset.UtcNow.AddHours(12);
        await Assert.That(expiry).IsEqualTo(expected).Within(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task NoExpiry_WithOldLastModified_HeuristicIsCapped()
    {
        var path = CachePath();
        var server = new FakeServer(null, "one")
        {
            LastModified = DateTimeOffset.UtcNow.AddYears(-10)
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);

        await client.GetStringAsync("http://example.com/heuristic-cap");

        var expiry = Timestamp.FromPath(Directory.GetFiles(path, "*.bin").Single()).Expiry!.Value;
        await Assert.That(expiry).IsLessThanOrEqualTo(DateTimeOffset.UtcNow.AddDays(1).AddMinutes(1));
    }

    [Test]
    public async Task AlwaysRevalidate_IgnoresMaxAgeAndMinFreshness()
    {
        var cacheDirectory = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            }
        };

        #region AlwaysRevalidate

        using var handler = new ReplicantHandler(
            cacheDirectory,
            server,
            alwaysRevalidate: true);

        #endregion

        using var client = new HttpClient(handler);
        var uri = "http://example.com/always-revalidate";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("two");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"", "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AlwaysRevalidate_HttpCache()
    {
        var path = CachePath();
        var mock = new MockHttpClient(
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent("")
            });
        await using var cache = new HttpCache(path, mock, alwaysRevalidate: true);
        await cache.AddItemAsync("http://test/always", "content", expiry: DateTimeOffset.UtcNow.AddDays(1), etag: "\"e\"");

        using var result = await cache.DownloadAsync("http://test/always");

        await Assert.That(result.Revalidated).IsTrue();
        await Assert.That(await result.AsStringAsync(default)).IsEqualTo("content");
        await Assert.That(mock.Requests).HasSingleItem();
    }

    [Test]
    public async Task ErrorWithNoStore_WithStaleIfError_ReturnsStale()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached")
            },
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("error"),
                Headers =
                {
                    CacheControl = new()
                    {
                        NoStore = true
                    }
                }
            });
        using var handler = new ReplicantHandler(path, inner, staleIfError: true);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/error-no-store-stale";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");

        using var response = await client.GetAsync(uri);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("cached");
    }

    [Test]
    public async Task ErrorWithNoStore_WithStaleIfError_HttpCache_ReturnsStale()
    {
        var path = CachePath();
        var mock = new MockHttpClient(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("error"),
                Headers =
                {
                    CacheControl = new()
                    {
                        NoStore = true
                    }
                }
            });
        await using var cache = new HttpCache(path, mock);
        var uri = "http://test/error-no-store-stale";
        await cache.AddItemAsync(uri, "cached", expiry: DateTimeOffset.UtcNow.AddDays(-1));

        await Assert.That(await cache.StringAsync(uri, staleIfError: true)).IsEqualTo("cached");
        await Assert.That(mock.Requests).HasSingleItem();
    }

    [Test]
    public async Task NotModifiedWithNoStore_IsHit()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached"),
                Headers =
                {
                    ETag = new("\"v1\"")
                }
            },
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent(""),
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
        var uri = "http://example.com/not-modified-no-store";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");
    }

    [Test]
    public async Task Cache404WithNoStore_OnRevalidation_KeepsCachedEntry()
    {
        var path = CachePath();
        var inner = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("cached")
            },
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("gone"),
                Headers =
                {
                    CacheControl = new()
                    {
                        NoStore = true
                    }
                }
            },
            new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new StringContent("")
            });
        using var handler = new ReplicantHandler(path, inner, cache404: true);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/cache404-no-store";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");

        using (var response = await client.GetAsync(uri))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }

        // no-store applies to a 404 even with cache404, so the cached entry is not replaced
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("cached");
    }

    [Test]
    public async Task MaxAge_TakesPrecedenceOverPastExpires()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            },
            Expires = "Thu, 01 Jan 2015 00:00:00 GMT"
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/max-age-past-expires";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        // Still fresh from max-age, so no request is sent
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(server.SentIfNoneMatch).HasSingleItem();
        await Assert.That(StoredExpiry(path)).IsEqualTo(DateTimeOffset.UtcNow.AddDays(1)).Within(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task MaxAgeZero_TakesPrecedenceOverFutureExpires()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.Zero
            },
            Expires = DateTimeOffset.UtcNow.AddDays(1).ToString("R")
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/max-age-zero-future-expires";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("two");
        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NotModified_RefreshesExpiry()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            }
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/not-modified-refresh";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        Expire(path);

        // Revalidated: the 304 carries max-age, so the entry is fresh again
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(StoredExpiry(path)).IsEqualTo(DateTimeOffset.UtcNow.AddDays(1)).Within(TimeSpan.FromMinutes(1));

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(server.Statuses)
            .IsEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.NotModified }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NotModified_RefreshesExpiry_Sync()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            }
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/not-modified-refresh-sync";

        string Get()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = client.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            return reader.ReadToEnd();
        }

        await Assert.That(Get()).IsEqualTo("one");
        Expire(path);

        await Assert.That(Get()).IsEqualTo("one");
        await Assert.That(StoredExpiry(path)).IsEqualTo(DateTimeOffset.UtcNow.AddDays(1)).Within(TimeSpan.FromMinutes(1));

        server.Etag = "\"v2\"";
        server.Content = "two";

        await Assert.That(Get()).IsEqualTo("one");
        await Assert.That(server.Statuses)
            .IsEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.NotModified }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NotModified_WithoutCacheHeaders_UsesStoredMaxAge()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            CacheControl = new()
            {
                MaxAge = TimeSpan.FromDays(1)
            },
            CacheHeadersOnNotModified = false
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/not-modified-stored-max-age";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        Expire(path);

        // The 304 has no Cache-Control, so the stored max-age applies from now
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(StoredExpiry(path)).IsEqualTo(DateTimeOffset.UtcNow.AddDays(1)).Within(TimeSpan.FromMinutes(1));
        await Assert.That(server.Statuses)
            .IsEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.NotModified }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NotModified_WithStoredPastExpires_StaysExpired()
    {
        var path = CachePath();
        var server = new FakeServer("\"v1\"", "one")
        {
            Expires = "Thu, 01 Jan 2015 00:00:00 GMT",
            CacheHeadersOnNotModified = false
        };
        using var handler = new ReplicantHandler(path, server);
        using var client = new HttpClient(handler);
        var uri = "http://example.com/not-modified-stored-past-expires";

        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        // The stored Expires is an absolute time in the past, so a 304 without new headers leaves the entry expired
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");
        await Assert.That(await client.GetStringAsync(uri)).IsEqualTo("one");

        await Assert.That(server.SentIfNoneMatch)
            .IsEquivalentTo(new[] { null, "\"v1\"", "\"v1\"" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NotModified_RefreshesExpiry_HttpCache()
    {
        var path = CachePath();
        var notModified = new HttpResponseMessage(HttpStatusCode.NotModified)
        {
            Content = new StringContent(""),
            Headers =
            {
                CacheControl = new()
                {
                    MaxAge = TimeSpan.FromDays(1)
                }
            }
        };
        var mock = new MockHttpClient(notModified);
        await using var cache = new HttpCache(path, mock);
        var uri = "http://test/not-modified-refresh";
        await cache.AddItemAsync(uri, "content", expiry: DateTimeOffset.UtcNow.AddDays(-1), etag: "\"e\"");

        using (var result = await cache.DownloadAsync(uri))
        {
            await Assert.That(result.Revalidated).IsTrue();
            await Assert.That(await result.AsStringAsync(default)).IsEqualTo("content");
        }

        await Assert.That(StoredExpiry(path)).IsEqualTo(DateTimeOffset.UtcNow.AddDays(1)).Within(TimeSpan.FromMinutes(1));
        await Assert.That(mock.Requests).HasSingleItem();
    }

    static void Expire(string path) =>
        File.SetLastWriteTimeUtc(Directory.GetFiles(path, "*.bin").Single(), DateTime.UtcNow.AddDays(-1));

    static DateTimeOffset StoredExpiry(string path) =>
        Timestamp.FromPath(Directory.GetFiles(path, "*.bin").Single()).Expiry!.Value;

    class FakeServer(string? etag, string content) :
        HttpMessageHandler
    {
        public string? Etag { get; set; } = etag;
        public string Content { get; set; } = content;
        public CacheControlHeaderValue? CacheControl { get; set; }
        public string? Expires { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public List<string?> SentIfNoneMatch { get; } = [];
        public List<HttpStatusCode> Statuses { get; } = [];
        public bool CacheHeadersOnNotModified { get; set; } = true;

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

            var notModified = Etag != null && ifNoneMatch == Etag;
            var response = notModified
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Content = new StringContent("")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Content)
                };
            Statuses.Add(response.StatusCode);

            if (Etag != null)
            {
                response.Headers.TryAddWithoutValidation("ETag", Etag);
            }

            if (notModified && !CacheHeadersOnNotModified)
            {
                return response;
            }

            response.Headers.CacheControl = CacheControl;
            if (Expires != null)
            {
                response.Content.Headers.TryAddWithoutValidation("Expires", Expires);
            }

            response.Content.Headers.LastModified = LastModified;
            return response;
        }
    }
}
