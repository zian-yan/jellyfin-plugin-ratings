using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Configuration;
using Jellyfin.Plugin.Ratings.Core;
using Jellyfin.Plugin.Ratings.Sources;
using Jellyfin.Plugin.Ratings.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Ratings.Tests;

public class OptimizationTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class StubSource : IRatingSource
    {
        private readonly Func<PluginConfiguration, bool> _enabled;
        private readonly Func<RatingQuery, SourceContext, CancellationToken, Task<SourceResult>> _fetch;

        public StubSource(
            string key,
            int order,
            Func<PluginConfiguration, bool> enabled,
            Func<RatingQuery, SourceContext, CancellationToken, Task<SourceResult>> fetch)
        {
            Key = key;
            Order = order;
            _enabled = enabled;
            _fetch = fetch;
        }

        public string Key { get; }

        public int Order { get; }

        public bool IsEnabled(PluginConfiguration config) => _enabled(config);

        public Task<SourceResult> FetchAsync(RatingQuery query, SourceContext context, CancellationToken cancellationToken)
            => _fetch(query, context, cancellationToken);
    }

    private sealed class ChunkedNoLengthContent : HttpContent
    {
        private readonly byte[] _chunk;
        private readonly int _repeat;

        public ChunkedNoLengthContent(int chunkSize, int repeat)
        {
            _chunk = new byte[chunkSize];
            Array.Fill(_chunk, (byte)'a');
            _repeat = repeat;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var i = 0; i < _repeat; i++)
            {
                await stream.WriteAsync(_chunk);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class SyncProgress : IProgress<double>
    {
        public double Value { get; private set; }

        public void Report(double value) => Value = value;
    }

    [Fact]
    public void CacheKeyUsesStableSchemaVersion()
    {
        var query = new RatingQuery { MediaType = "movie", TmdbId = "550", ImdbId = "tt0137523" };
        Assert.StartsWith(RatingQuery.CacheSchemaVersion + "|", query.CacheKey(), StringComparison.Ordinal);
        Assert.Equal("s1|movie|550|tt0137523|-|-", query.CacheKey());
    }

    [Fact]
    public async Task CacheLoadsLegacyFlatFormatAndSkipsLegacyVersionedKeys()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jfr-legacy-" + Guid.NewGuid().ToString("N"));
        var paths = new FakeApplicationPaths(directory);
        try
        {
            var ratingsDir = Path.Combine(directory, "ratings");
            Directory.CreateDirectory(ratingsDir);
            var now = DateTimeOffset.UtcNow;

            var legacyPayload = new Dictionary<string, RatingCacheEntry>
            {
                ["s1|movie|550|-|-|-"] = new()
                {
                    Value = new RatingsResponse
                    {
                        Title = "Fight Club",
                        Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.8, 10) }
                    },
                    FetchedAt = now,
                    ExpiresAt = now.AddHours(6)
                },
                ["v1.2.4|movie|999|-|-|-"] = new()
                {
                    Value = new RatingsResponse
                    {
                        Title = "Legacy Versioned",
                        Ratings = { RatingEntry.Create("IMDb", "IMDb", 7.1, 10) }
                    },
                    FetchedAt = now,
                    ExpiresAt = now.AddHours(6)
                }
            };

            var cachePath = Path.Combine(ratingsDir, "ratings-cache.json");
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(legacyPayload, RatingsController.JsonOptions));

            using var cache = new RatingCache(paths, NullLogger<RatingCache>.Instance);
            await cache.EnsureLoadedAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.True(cache.TryGet("s1|movie|550|-|-|-", out var kept));
            Assert.Equal("Fight Club", kept!.Title);
            Assert.False(cache.TryGet("v1.2.4|movie|999|-|-|-", out _));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CorruptCacheFileIsQuarantinedAndStartsCleanly()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jfr-corrupt-" + Guid.NewGuid().ToString("N"));
        var paths = new FakeApplicationPaths(directory);
        try
        {
            var ratingsDir = Path.Combine(directory, "ratings");
            Directory.CreateDirectory(ratingsDir);
            var cachePath = Path.Combine(ratingsDir, "ratings-cache.json");
            await File.WriteAllTextAsync(cachePath, "{ this is broken json");

            using var cache = new RatingCache(paths, NullLogger<RatingCache>.Instance);
            await cache.EnsureLoadedAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(0, cache.Count);
            Assert.True(File.Exists(cachePath + ".corrupt"));
            Assert.False(File.Exists(cachePath));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void FingerprintChangeTreatsFreshEntryAsStale()
    {
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        var response = new RatingsResponse
        {
            Title = "Inception",
            Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.8, 10) }
        };

        cache.Set("s1|movie|27205|-|-|-", response, 720, sourcesFingerprint: "fp-old");

        Assert.True(cache.TryGet("s1|movie|27205|-|-|-", "fp-old", out _));
        Assert.False(cache.TryGet("s1|movie|27205|-|-|-", "fp-new", out _));
        Assert.True(cache.TryGetStale("s1|movie|27205|-|-|-", "fp-new", out var stale, out _));
        Assert.Equal("Inception", stale!.Title);
    }

    [Fact]
    public async Task NegativeCacheIsMemoryOnlyAndNeverOverwritesRatings()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jfr-neg-" + Guid.NewGuid().ToString("N"));
        var paths = new FakeApplicationPaths(directory);
        try
        {
            using (var cache = new RatingCache(paths, NullLogger<RatingCache>.Instance))
            {
                await cache.EnsureLoadedAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
                cache.SetNegative("s1|movie|101|-|-|-", new RatingsResponse { Title = "Empty" }, 3, "fp1");
                Assert.True(cache.TryGet("s1|movie|101|-|-|-", "fp1", out _));

                cache.Set("s1|movie|202|-|-|-", new RatingsResponse
                {
                    Title = "HasScore",
                    Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.1, 10) }
                }, 60, "fp1");

                // 负缓存绝不能覆盖已有有效评分
                cache.SetNegative("s1|movie|202|-|-|-", new RatingsResponse { Title = "EmptyOverwrite" }, 3, "fp1");
                Assert.True(cache.TryGet("s1|movie|202|-|-|-", "fp1", out var kept));
                Assert.Equal("HasScore", kept!.Title);
                Assert.Single(kept.Ratings);

                await cache.FlushAsync(force: true);
            }

            using var reopened = new RatingCache(paths, NullLogger<RatingCache>.Instance);
            await reopened.EnsureLoadedAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

            Assert.False(reopened.TryGet("s1|movie|101|-|-|-", out _));
            Assert.True(reopened.TryGet("s1|movie|202|-|-|-", out var restored));
            Assert.Equal("HasScore", restored!.Title);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void CachePerformsBatchLruEvictionKeepingHotEntries()
    {
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance, maxEntriesOverride: 10);
        for (var i = 0; i < 10; i++)
        {
            cache.Set($"k{i}", new RatingsResponse
            {
                Title = $"T{i}",
                Ratings = { RatingEntry.Create("IMDb", "IMDb", 7.0, 10) }
            }, 60);
            Thread.Sleep(2);
        }

        // 访问 k0 使其成为最近使用热点
        Assert.True(cache.TryGet("k0", out _));
        Thread.Sleep(2);

        // 第 11 条触发批量淘汰（10 → 9）
        cache.Set("k10", new RatingsResponse
        {
            Title = "T10",
            Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.0, 10) }
        }, 60);

        Assert.True(cache.Count <= 10);
        Assert.True(cache.TryGet("k0", out _));
        Assert.True(cache.TryGet("k10", out _));
        Assert.False(cache.TryGet("k1", out _));
    }

    [Fact]
    public async Task AggregatorDeduplicatesConcurrentRequestsAndReleasesInFlight()
    {
        var fetchCalls = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            async (_, _, ct) =>
            {
                Interlocked.Increment(ref fetchCalls);
                await gate.Task.WaitAsync(ct);
                var result = new SourceResult { Title = "Dune", Year = 2021 };
                result.Ratings.Add(RatingEntry.Create("IMDb", "IMDb", 8.0, 10));
                return result;
            });

        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration { EnableMdbList = true, EnableTmdb = false, CacheMinutes = 60 };
        var query = new RatingQuery { MediaType = "movie", TmdbId = "438631" };

        var tasks = Enumerable.Range(0, 6)
            .Select(_ => aggregator.GetAsync(query, config, CancellationToken.None))
            .ToArray();

        await Task.Delay(30);
        gate.SetResult(true);
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, fetchCalls);
        Assert.Equal(0, aggregator.InFlightCount);
        Assert.All(responses, r => Assert.Single(r.Ratings));
    }

    [Fact]
    public async Task AggregatorGraceTimeoutReturnsPartialAndBackfillsWithoutDuplicateMerge()
    {
        var slowGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            (_, _, _) =>
            {
                var res = new SourceResult { Title = "Matrix", Year = 1999 };
                res.Ratings.Add(RatingEntry.Create("IMDb", "IMDb", 8.7, 10, null, 10));
                return Task.FromResult(res);
            });

        var fastEnrichment = new StubSource(
            "kinopoisk",
            110,
            c => c.EnableKinopoisk,
            (_, _, _) =>
            {
                var res = new SourceResult { Error = "kinopoisk-note" };
                res.Ratings.Add(RatingEntry.Create("Kinopoisk", "kinopoisk", 8.5, 10, null, 110));
                return Task.FromResult(res);
            });

        var slowEnrichment = new StubSource(
            "douban",
            120,
            c => c.EnableDouban,
            async (_, _, ct) =>
            {
                await slowGate.Task.WaitAsync(ct);
                var res = new SourceResult();
                res.Ratings.Add(RatingEntry.Create("Douban", "douban", 91, 100, null, 120));
                return res;
            });

        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist, fastEnrichment, slowEnrichment });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration
        {
            EnableMdbList = true,
            EnableTmdb = false,
            EnableKinopoisk = true,
            EnableDouban = true,
            ExposeErrors = true,
            EnrichmentGraceMs = 80,
            CacheMinutes = 60
        };
        var query = new RatingQuery { MediaType = "movie", TmdbId = "603", Title = "Matrix", Year = 1999 };

        var partial = await aggregator.GetAsync(query, config, CancellationToken.None);
        Assert.True(partial.Partial);
        Assert.Equal(2, partial.Ratings.Count);
        Assert.Contains("\"partial\":true", JsonSerializer.Serialize(partial, RatingsController.JsonOptions));

        slowGate.SetResult(true);
        await Task.Delay(80);

        var full = await aggregator.GetAsync(query, config, CancellationToken.None);
        Assert.Null(full.Partial);
        Assert.True(full.FromCache);
        Assert.Equal(3, full.Ratings.Count);
        Assert.Single(full.Errors, e => e == "kinopoisk-note");
        Assert.DoesNotContain("\"partial\"", JsonSerializer.Serialize(full, RatingsController.JsonOptions));
    }

    [Fact]
    public async Task AggregatorSkipsImdbResolutionWhenNoEnrichmentNeedsIt()
    {
        var resolveCalls = 0;
        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            (_, _, _) =>
            {
                var res = new SourceResult { Title = "Solo", Year = 2018 };
                res.Ratings.Add(RatingEntry.Create("IMDb", "IMDb", 6.9, 10));
                return Task.FromResult(res);
            });
        var tmdb = new StubSource("tmdb", 5, c => c.EnableTmdb, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(
            tmdb,
            mdblist,
            new IRatingSource[] { tmdb, mdblist },
            (_, _, _) =>
            {
                Interlocked.Increment(ref resolveCalls);
                return Task.FromResult<string?>("tt3778644");
            });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration { EnableMdbList = true, EnableTmdb = true, CacheMinutes = 60 };
        var query = new RatingQuery { MediaType = "movie", TmdbId = "348350" };

        var result = await aggregator.GetAsync(query, config, CancellationToken.None);
        Assert.Single(result.Ratings);
        Assert.Equal(0, resolveCalls);
        Assert.Null(query.ImdbId);
    }

    [Fact]
    public async Task Http429DoesNotTriggerSourceHealthCooldown()
    {
        var douban = new StubSource(
            "douban",
            120,
            c => c.EnableDouban,
            (_, _, _) => Task.FromResult(SourceResult.Failed("douban: HTTP 429", 429)));
        var mdblist = new StubSource("mdblist", 10, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist, douban });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        var health = new SourceHealth();
        using var aggregator = new RatingAggregator(http, cache, health, NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration
        {
            EnableMdbList = false,
            EnableTmdb = false,
            EnableDouban = true,
            FailureThreshold = 2,
            CacheMinutes = 0
        };

        for (var i = 0; i < 4; i++)
        {
            await aggregator.GetAsync(new RatingQuery { MediaType = "movie", TmdbId = (100 + i).ToString() }, config, CancellationToken.None);
        }

        Assert.True(health.IsAvailable("douban"));
    }

    [Fact]
    public async Task WikidataCombinedQueryParsesAllIdsAndDeduplicatesRequests()
    {
        var calls = 0;
        const string SparqlJson = """
        {
          "results": {
            "bindings": [
              {
                "anilist": { "type": "literal", "value": "21519" },
                "rtid": { "type": "literal", "value": "m/your_name_2017" },
                "douban": { "type": "literal", "value": "26683290" },
                "film": { "type": "literal", "value": "https://www.allocine.fr/film/fichefilm_gen_cfilm=249877.html" }
              }
            ]
          }
        }
        """;

        using var http = new RatingsHttp(
            NullLogger<RatingsHttp>.Instance,
            _ => new StubHttpMessageHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(30, ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SparqlJson, Encoding.UTF8, "application/sparql-results+json")
                };
            }));

        var wikidata = new WikidataHelper(http);
        var config = new PluginConfiguration();

        var t1 = wikidata.GetAniListIdAsync("tt5311514", config, NullLogger.Instance, CancellationToken.None);
        var t2 = wikidata.GetRottenTomatoesIdAsync("tt5311514", config, NullLogger.Instance, CancellationToken.None);
        var t3 = wikidata.GetDoubanIdAsync("tt5311514", config, NullLogger.Instance, CancellationToken.None);
        var t4 = wikidata.GetAllocineIdAsync("tt5311514", config, NullLogger.Instance, CancellationToken.None);

        await Task.WhenAll(t1, t2, t3, t4);

        Assert.Equal(1, calls);
        Assert.Equal("21519", await t1);
        Assert.Equal("m/your_name_2017", await t2);
        Assert.Equal("26683290", await t3);
        var (allocineId, isFilm) = await t4;
        Assert.Equal("249877", allocineId);
        Assert.True(isFilm);
        Assert.Equal(1, wikidata.Count);

        // 再次查询应命中内存缓存
        var cachedDouban = await wikidata.GetDoubanIdAsync("tt5311514", config, NullLogger.Instance, CancellationToken.None);
        Assert.Equal("26683290", cachedDouban);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RatingsHttpReplacesClientOnProxyChangeAndEnforcesResponseLimit()
    {
        var createdProxies = new List<string>();
        using var http = new RatingsHttp(
            NullLogger<RatingsHttp>.Instance,
            proxy =>
            {
                createdProxies.Add(proxy);
                return new StubHttpMessageHandler((req, _) =>
                {
                    if (req.RequestUri!.AbsolutePath.Contains("big-header"))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(new string('x', 8192), Encoding.UTF8, "text/plain")
                        });
                    }

                    if (req.RequestUri.AbsolutePath.Contains("big-chunked"))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ChunkedNoLengthContent(1024, 8)
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                    });
                });
            },
            maxResponseBytes: 4096);

        var cfg1 = new PluginConfiguration { HttpProxy = string.Empty };
        var ok = await http.GetAsync("https://example.test/ok", cfg1, NullLogger.Instance);
        Assert.True(ok.Ok);
        Assert.Equal(string.Empty, http.CurrentProxy);

        var tooBigHeader = await http.GetAsync("https://example.test/big-header", cfg1, NullLogger.Instance);
        Assert.False(tooBigHeader.Ok);
        Assert.Equal("response too large", tooBigHeader.Error);

        var tooBigChunked = await http.GetAsync("https://example.test/big-chunked", cfg1, NullLogger.Instance);
        Assert.False(tooBigChunked.Ok);
        Assert.Equal("response too large", tooBigChunked.Error);

        var cfg2 = new PluginConfiguration { HttpProxy = "http://127.0.0.1:7890" };
        var ok2 = await http.GetAsync("https://example.test/ok", cfg2, NullLogger.Instance);
        Assert.True(ok2.Ok);
        Assert.Equal("http://127.0.0.1:7890", http.CurrentProxy);
        Assert.Equal(2, createdProxies.Count);
        Assert.Equal(1, http.RetiredClientCount);
    }

    [Fact]
    public void RequestThrottleEnforcesHardCap()
    {
        var throttle = new RequestThrottle(maxTrackedClients: 20);
        for (var i = 0; i < 40; i++)
        {
            throttle.TryAcquire("ip:10.0.0." + i, 100, out _);
        }

        Assert.True(throttle.TrackedClients <= 20);
    }

    [Fact]
    public async Task CachePrewarmTaskSkipsCachedItemsAndRespectsMaxLimit()
    {
        var fetchedIds = new List<string>();
        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            (query, _, _) =>
            {
                lock (fetchedIds)
                {
                    fetchedIds.Add(query.TmdbId ?? string.Empty);
                }

                var res = new SourceResult { Title = query.Title };
                res.Ratings.Add(RatingEntry.Create("IMDb", "IMDb", 7.8, 10));
                return Task.FromResult(res);
            });
        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration
        {
            EnableMdbList = true,
            EnableTmdb = false,
            CacheMinutes = 60,
            PrewarmMaxItems = 10,
            PrewarmConcurrency = 2
        };

        // 预置条目 1 为已命中新鲜缓存
        var cachedKey = new RatingQuery { MediaType = "movie", TmdbId = "1" }.CacheKey();
        cache.Set(cachedKey, new RatingsResponse
        {
            Title = "AlreadyCached",
            Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.5, 10) }
        }, 60, config.ComputeSourcesFingerprint());

        var allItems = Enumerable.Range(1, 15)
            .Select(i => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = "Movie " + i })
            .ToList();

        var queryMap = allItems.Select((item, idx) => (item, idx: idx + 1))
            .ToDictionary(
                x => x.item.Id,
                x => new RatingQuery
                {
                    ItemId = x.item.Id,
                    MediaType = "movie",
                    // 第 2 条故意无外部 ID，应被跳过
                    TmdbId = x.idx == 2 ? null : x.idx.ToString(),
                    Title = x.item.Name
                });

        var task = new CachePrewarmTask(
            (start, limit) => allItems.Skip(start).Take(limit).ToList(),
            item => queryMap[item.Id],
            aggregator,
            NullLogger<CachePrewarmTask>.Instance,
            () => config,
            TimeSpan.Zero);

        Assert.Empty(task.GetDefaultTriggers());

        var progress = new SyncProgress();
        await task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(10, fetchedIds.Count);
        Assert.DoesNotContain("1", fetchedIds);
        Assert.DoesNotContain(string.Empty, fetchedIds);
        Assert.Equal(100.0, progress.Value);
    }

    [Fact]
    public async Task AggregatorDisposeCancelsRunningBackgroundRevalidation()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            async (_, _, ct) =>
            {
                started.TrySetResult(true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult(true);
                    throw;
                }

                return SourceResult.Empty();
            });
        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration { EnableMdbList = true, EnableTmdb = false, CacheMinutes = 60 };
        var query = new RatingQuery { MediaType = "movie", TmdbId = "550" };
        cache.Set(query.CacheKey(), new RatingsResponse
        {
            Title = "Old",
            Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.0, 10) }
        }, 60, sourcesFingerprint: "old-fp");

        // 指纹不一致命中 stale 并触发后台刷新
        var stale = await aggregator.GetAsync(query, config, CancellationToken.None);
        Assert.True(stale.FromCache);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        aggregator.Dispose();

        Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CachePrewarmTaskStopsOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var mdblist = new StubSource(
            "mdblist",
            10,
            c => c.EnableMdbList,
            (_, _, ct) =>
            {
                Interlocked.Increment(ref calls);
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(SourceResult.Empty());
            });
        var tmdb = new StubSource("tmdb", 5, _ => false, (_, _, _) => Task.FromResult(SourceResult.Empty()));
        var registry = new SourceRegistry(tmdb, mdblist, new IRatingSource[] { tmdb, mdblist });

        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), NullLogger<RatingAggregator>.Instance, new WikidataHelper(http), registry);

        var config = new PluginConfiguration { EnableMdbList = true, EnableTmdb = false, CacheMinutes = 60, PrewarmMaxItems = 20, PrewarmConcurrency = 1 };
        var items = Enumerable.Range(1, 20).Select(i => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = "M" + i }).ToList();

        var task = new CachePrewarmTask(
            (start, limit) => items.Skip(start).Take(limit).ToList(),
            item => new RatingQuery { ItemId = item.Id, MediaType = "movie", TmdbId = item.Name!.Substring(1), Title = item.Name },
            aggregator,
            NullLogger<CachePrewarmTask>.Instance,
            () => config,
            TimeSpan.Zero);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.ExecuteAsync(new Progress<double>(), cts.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CacheMaintenanceTaskPrunesAllCaches()
    {
        using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
        using var cache = new RatingCache(null, NullLogger<RatingCache>.Instance);
        var throttle = new RequestThrottle(maxTrackedClients: 20);
        var wikidata = new WikidataHelper(http);
        var task = new CacheMaintenanceTask(cache, throttle, wikidata, NullLogger<CacheMaintenanceTask>.Instance);

        var progress = new SyncProgress();
        await task.ExecuteAsync(progress, CancellationToken.None);
        Assert.Equal(100.0, progress.Value);
    }
}
