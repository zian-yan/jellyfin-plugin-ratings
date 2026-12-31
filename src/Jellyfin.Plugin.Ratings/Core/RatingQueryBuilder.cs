using System;
using Jellyfin.Plugin.Ratings.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Core;

/// <summary>
/// 从 Jellyfin 媒体库条目构建标准化的 <see cref="RatingQuery"/>。
/// 供 API 控制器与预热任务共享，确保缓存键与 Provider ID 解析完全一致。
/// </summary>
public static class RatingQueryBuilder
{
    public static RatingQuery FromItem(
        BaseItem item,
        ILibraryManager libraryManager,
        ILogger logger,
        int? seasonOverride = null,
        int? episodeOverride = null)
    {
        var mediaType = item is Series or Season or Episode ? "show" : "movie";
        int? season = seasonOverride;
        int? episode = episodeOverride;

        BaseItem providerSource = item;

        if (item is Episode episodeItem)
        {
            season ??= episodeItem.ParentIndexNumber;
            episode ??= episodeItem.IndexNumber;
            providerSource = ResolveSeries(episodeItem.SeriesId, libraryManager, logger) ?? item;
        }
        else if (item is Season seasonItem)
        {
            season ??= seasonItem.IndexNumber;
            providerSource = ResolveSeries(seasonItem.SeriesId, libraryManager, logger) ?? item;
        }

        var tmdbId = RatingQuery.SanitizeId(
            JellyfinCompat.GetProviderId(providerSource, MetadataProvider.Tmdb)
            ?? JellyfinCompat.GetProviderId(item, MetadataProvider.Tmdb));
        var imdbId = RatingQuery.SanitizeId(
            JellyfinCompat.GetProviderId(providerSource, MetadataProvider.Imdb)
            ?? JellyfinCompat.GetProviderId(item, MetadataProvider.Imdb));

        return new RatingQuery
        {
            ItemId = item.Id,
            MediaType = mediaType,
            TmdbId = tmdbId,
            ImdbId = imdbId,
            Title = item.Name,
            Year = item.ProductionYear,
            Season = mediaType == "show" ? season : null,
            Episode = episode
        };
    }

    private static BaseItem? ResolveSeries(Guid seriesId, ILibraryManager libraryManager, ILogger logger)
    {
        if (seriesId == Guid.Empty)
        {
            return null;
        }

        try
        {
            return libraryManager.GetItemById(seriesId);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[Ratings] 回溯剧集失败 {SeriesId}", seriesId);
            return null;
        }
    }
}
