using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Configuration;
using Jellyfin.Plugin.Ratings.Sources;

namespace Jellyfin.Plugin.Ratings.Core;

/// <summary>数据源注册表：新增来源只改这里一处。</summary>
public sealed class SourceRegistry
{
    private readonly Func<RatingQuery, SourceContext, CancellationToken, Task<string?>> _imdbResolver;

    public SourceRegistry()
    {
        var tmdb = new TmdbSource();
        var mdblist = new MdbListSource();
        Tmdb = tmdb;
        MdbList = mdblist;
        _imdbResolver = tmdb.ResolveImdbIdAsync;
        All = new IRatingSource[]
        {
            tmdb,
            mdblist,
            new AniListSource(),
            new KinopoiskSource(),
            new DoubanSource(),
            new AllocineSource(),
            new CertificationsSource()
        };
    }

    internal SourceRegistry(
        IRatingSource tmdb,
        IRatingSource mdblist,
        IReadOnlyList<IRatingSource> all,
        Func<RatingQuery, SourceContext, CancellationToken, Task<string?>>? imdbResolver = null)
    {
        Tmdb = tmdb;
        MdbList = mdblist;
        All = all;
        _imdbResolver = imdbResolver ?? ((_, _, _) => Task.FromResult<string?>(null));
    }

    public IRatingSource Tmdb { get; }

    public IRatingSource MdbList { get; }

    public IReadOnlyList<IRatingSource> All { get; }

    public Task<string?> ResolveImdbIdAsync(RatingQuery query, SourceContext context, CancellationToken cancellationToken)
        => _imdbResolver(query, context, cancellationToken);
}

/// <summary>统一的配置读取入口，兼容插件实例尚未构造的极早期调用。</summary>
public static class ConfigProvider
{
    private static readonly PluginConfiguration Fallback = new();

    public static PluginConfiguration Current => Plugin.Instance?.Configuration ?? Fallback;
}
