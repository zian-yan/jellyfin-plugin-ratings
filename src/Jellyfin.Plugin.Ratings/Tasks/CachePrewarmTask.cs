using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Configuration;
using Jellyfin.Plugin.Ratings.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Tasks;

/// <summary>
/// 可选的手动评分缓存预热任务：分页扫描电影与剧集，跳过已有新鲜缓存的条目，
/// 按配置的条数上限与低并发节流拉取外部评分并落盘。默认不配置自动触发器，避免无感知消耗外部 API 配额。
/// </summary>
public sealed class CachePrewarmTask : IScheduledTask
{
    private const int PageSize = 200;

    private readonly Func<int, int, IReadOnlyList<BaseItem>> _pageFetcher;
    private readonly Func<BaseItem, RatingQuery> _queryFactory;
    private readonly RatingAggregator _aggregator;
    private readonly ILogger<CachePrewarmTask> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly TimeSpan _pacingDelay;

    public CachePrewarmTask(
        ILibraryManager libraryManager,
        RatingAggregator aggregator,
        ILogger<CachePrewarmTask> logger)
        : this(
            (startIndex, limit) => libraryManager.GetItemsResult(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
                Recursive = true,
                IsVirtualItem = false,
                StartIndex = startIndex,
                Limit = limit
            }).Items,
            item => RatingQueryBuilder.FromItem(item, libraryManager, logger),
            aggregator,
            logger,
            () => ConfigProvider.Current,
            TimeSpan.FromMilliseconds(150))
    {
    }

    internal CachePrewarmTask(
        Func<int, int, IReadOnlyList<BaseItem>> pageFetcher,
        Func<BaseItem, RatingQuery> queryFactory,
        RatingAggregator aggregator,
        ILogger<CachePrewarmTask> logger,
        Func<PluginConfiguration> configProvider,
        TimeSpan? pacingDelay = null)
    {
        _pageFetcher = pageFetcher;
        _queryFactory = queryFactory;
        _aggregator = aggregator;
        _logger = logger;
        _configProvider = configProvider;
        _pacingDelay = pacingDelay ?? TimeSpan.Zero;
    }

    public string Name => "评分缓存预热";

    public string Key => "JellyfinRatingsCachePrewarm";

    public string Description => "手动预热媒体库中电影与剧集的外部评分缓存，自动跳过缺少外部 ID 或已命中新鲜缓存的条目。默认不自动执行，可在需要时手动运行或自行添加定时触发。";

    public string Category => "Ratings";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = _configProvider();
        if (config.CacheMinutes <= 0)
        {
            _logger.LogInformation("[Ratings] 缓存时长为 0，跳过预热任务");
            progress?.Report(100);
            return;
        }

        await _aggregator.Cache.EnsureLoadedAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        var maxItems = Math.Clamp(config.PrewarmMaxItems, 10, 5000);
        var concurrency = Math.Clamp(config.PrewarmConcurrency, 1, 5);
        var fingerprint = config.ComputeSourcesFingerprint();

        var pending = new List<RatingQuery>(Math.Min(maxItems, 256));
        var scanned = 0;
        var skippedCached = 0;
        var skippedNoId = 0;
        var startIndex = 0;

        while (pending.Count < maxItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = _pageFetcher(startIndex, PageSize);
            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var item in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;

                var query = _queryFactory(item);
                if (!query.HasAnyId)
                {
                    skippedNoId++;
                    continue;
                }

                if (_aggregator.Cache.TryGet(query.CacheKey(), fingerprint, out _))
                {
                    skippedCached++;
                    continue;
                }

                pending.Add(query);
                if (pending.Count >= maxItems)
                {
                    break;
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }

            startIndex += batch.Count;
        }

        if (pending.Count == 0)
        {
            _logger.LogInformation(
                "[Ratings] 缓存预热完成：扫描 {Scanned} 条，已有缓存 {Cached} 条，无外部 ID {NoId} 条，无需抓取",
                scanned,
                skippedCached,
                skippedNoId);
            progress?.Report(100);
            return;
        }

        var completed = 0;
        var succeeded = 0;
        var failed = 0;
        var total = pending.Count;

        using var gate = new SemaphoreSlim(concurrency, concurrency);
        var workers = new List<Task>(total);

        foreach (var query in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            workers.Add(Task.Run(async () =>
            {
                try
                {
                    var result = await _aggregator.GetAsync(query, config, cancellationToken).ConfigureAwait(false);
                    if (result.Ratings.Count > 0)
                    {
                        Interlocked.Increment(ref succeeded);
                    }

                    if (_pacingDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_pacingDelay, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _logger.LogDebug(ex, "[Ratings] 预热抓取失败: {Title}", LogText.Clean(query.Title));
                }
                finally
                {
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(Math.Min(99.0, done * 100.0 / total));
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        await _aggregator.Cache.FlushAsync(force: false).ConfigureAwait(false);

        _logger.LogInformation(
            "[Ratings] 缓存预热完成：扫描 {Scanned} 条，抓取 {Total} 条（有评分 {Succeeded}，失败 {Failed}），跳过已缓存 {Cached} 条，无外部 ID {NoId} 条",
            scanned,
            total,
            succeeded,
            failed,
            skippedCached,
            skippedNoId);

        progress?.Report(100);
    }
}
