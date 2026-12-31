using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ratings.Core;
using Jellyfin.Plugin.Ratings.Sources;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Tasks;

/// <summary>
/// 缓存维护任务：定期清理超期评分缓存、过期限流桶与 Wikidata 映射缓存，避免长期运行内存膨胀。
/// Jellyfin 会自动发现插件程序集内的 IScheduledTask 实现。
/// </summary>
public sealed class CacheMaintenanceTask : IScheduledTask
{
    private readonly RatingCache _cache;
    private readonly RequestThrottle _throttle;
    private readonly WikidataHelper _wikidata;
    private readonly ILogger<CacheMaintenanceTask> _logger;

    public CacheMaintenanceTask(
        RatingCache cache,
        RequestThrottle throttle,
        WikidataHelper wikidata,
        ILogger<CacheMaintenanceTask> logger)
    {
        _cache = cache;
        _throttle = throttle;
        _wikidata = wikidata;
        _logger = logger;
    }

    public string Name => "评分缓存维护";

    public string Key => "JellyfinRatingsCacheMaintenance";

    public string Description => "清理 Jellyfin Ratings 插件中超过保留期的评分缓存、过期负缓存、过期限流记录与 Wikidata 映射缓存；刚过期但仍在保留期内的评分会保留，用于详情页秒开与后台刷新。";

    public string Category => "Ratings";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var removedCache = _cache.Prune();
        var removedThrottle = _throttle.Prune();
        var removedWikidata = _wikidata.Prune();
        _logger.LogInformation(
            "[Ratings] 缓存维护完成：评分清理 {RemovedCache} 条（剩余 {RemainingCache}），限流桶清理 {RemovedThrottle} 条（剩余 {RemainingThrottle}），Wikidata 清理 {RemovedWikidata} 条（剩余 {RemainingWikidata}）",
            removedCache,
            _cache.Count,
            removedThrottle,
            _throttle.TrackedClients,
            removedWikidata,
            _wikidata.Count);
        progress?.Report(100);
        return Task.CompletedTask;
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(6).Ticks
        };
    }
}
