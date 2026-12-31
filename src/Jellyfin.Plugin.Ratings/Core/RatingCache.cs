using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Core;

/// <summary>
/// 一条缓存的落盘形态。单独定义（而非 RatingCache 的私有嵌套类型）便于 JSON 反序列化。
/// </summary>
public sealed class RatingCacheEntry
{
    private long _lastAccessedTicks;

    public RatingsResponse Value { get; set; } = new();

    /// <summary>Gets or sets 数据实际抓取时间，用于淘汰与 stale 判定。</summary>
    public DateTimeOffset FetchedAt { get; set; }

    /// <summary>Gets or sets 新鲜期截止时间，超过即为 stale（仍可先渲染，等后台刷新）。</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Gets or sets 最近访问时间，作为批量 LRU 淘汰依据。</summary>
    public DateTimeOffset LastAccessedAt
    {
        get
        {
            var ticks = Volatile.Read(ref _lastAccessedTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : FetchedAt;
        }
        set => Volatile.Write(ref _lastAccessedTicks, value.UtcTicks);
    }

    /// <summary>Gets or sets 生成该缓存时的数据源配置指纹。</summary>
    public string? SourcesFingerprint { get; set; }

    /// <summary>Gets or sets 是否为短时内存负缓存（空结果，不落盘，不覆盖有效缓存）。</summary>
    [JsonIgnore]
    public bool IsNegative { get; set; }

    [JsonIgnore]
    internal long EffectiveLastAccessedTicks
    {
        get
        {
            var ticks = Volatile.Read(ref _lastAccessedTicks);
            return ticks > 0 ? ticks : FetchedAt.UtcTicks;
        }
    }

    internal void Touch(DateTimeOffset now) => Volatile.Write(ref _lastAccessedTicks, now.UtcTicks);
}

public readonly record struct RatingCacheStats(long FreshHits, long StaleHits, long NegativeHits, long Misses);

internal sealed class RatingCacheEnvelope
{
    public int FormatVersion { get; set; } = 2;

    public string SchemaVersion { get; set; } = RatingQuery.CacheSchemaVersion;

    public DateTimeOffset SavedAt { get; set; }

    public Dictionary<string, RatingCacheEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 双层评分缓存：内存热数据 + 磁盘持久化。
///
/// 设计要点（针对「首次打开详情页评分出现慢」）：
///   1. 落盘 → Jellyfin 重启后不必重新打外部接口，第一眼就有数据；
///   2. 过期不删 → 过期项仍可先返回（stale），同时后台刷新，详情页永远秒开；
///   3. 流式读写 + 脏标记防抖 + 原子替换 → 消除 LOH 大字符串分配，不阻塞请求线程；
///   4. 配置指纹 + 批量 LRU 淘汰 + 空结果短负缓存 → 配置变更即刻感知且长期运行内存有界。
///
/// 加载策略：构造时立即在后台读盘（不阻塞 DI 解析与首个请求），
/// 数据接口用 <see cref="EnsureLoadedAsync"/> 等一小会儿；等不到就按空缓存继续，
/// 而不是把「等磁盘」的代价硬塞给第一个用户。
/// </summary>
public sealed class RatingCache : IDisposable
{
    private const string CacheFileName = "ratings-cache.json";
    private const int CurrentFormatVersion = 2;

    /// <summary>首次变脏后的防抖落盘延迟。</summary>
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(10);

    /// <summary>保底周期写盘间隔（仅在脏标记未清时触发）。</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly ConcurrentDictionary<string, RatingCacheEntry> _items = new(StringComparer.Ordinal);
    private readonly ILogger<RatingCache> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly int? _maxEntriesOverride;
    private readonly TimeSpan? _retentionOverride;
    private readonly string? _filePath;
    private readonly Timer? _debounceTimer;
    private readonly Timer? _flushTimer;
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _dirty;
    private int _disposed;
    private int _loaded;
    private int _trimming;
    private long _freshHits;
    private long _staleHits;
    private long _negativeHits;
    private long _misses;

    public RatingCache(
        IApplicationPaths? applicationPaths,
        ILogger<RatingCache> logger,
        Func<PluginConfiguration>? configProvider = null,
        int? maxEntriesOverride = null,
        TimeSpan? retentionOverride = null)
    {
        _logger = logger;
        _configProvider = configProvider ?? (() => ConfigProvider.Current);
        _maxEntriesOverride = maxEntriesOverride;
        _retentionOverride = retentionOverride;

        // 落盘位置：{DataPath}/ratings/ratings-cache.json 。DataPath 在容器里通常是 /config/data。
        // applicationPaths 为 null（单元测试）时退化为纯内存缓存。
        try
        {
            if (applicationPaths is null)
            {
                _filePath = null;
            }
            else
            {
                var directory = Path.Combine(applicationPaths.DataPath, "ratings");
                Directory.CreateDirectory(directory);
                _filePath = Path.Combine(directory, CacheFileName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Ratings] 无法创建缓存目录，将只使用内存缓存");
            _filePath = null;
        }

        if (_filePath is null)
        {
            Interlocked.Exchange(ref _loaded, 1);
            _ready.TrySetResult(true);
            return;
        }

        // 后台加载：构造发生在 DI 解析期，不能在这里同步读一个可能几 MB 的文件
        _ = Task.Run(LoadAsync);

        _debounceTimer = new Timer(
            _ =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _ = FlushAsync(force: false);
                }
            },
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        _flushTimer = new Timer(
            _ =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    // FlushAsync 内部已 try/catch，不会产生未观察异常
                    _ = FlushAsync(force: false);
                }
            },
            null,
            FlushInterval,
            FlushInterval);
    }

    public int Count => _items.Count;

    public int MaxEntries => _maxEntriesOverride.HasValue
        ? Math.Max(4, _maxEntriesOverride.Value)
        : Math.Clamp(_configProvider().MaxCacheEntries, 500, 100_000);

    public TimeSpan StaleRetention => _retentionOverride
        ?? TimeSpan.FromDays(Math.Clamp(_configProvider().CacheRetentionDays, 1, 365));

    public int RetentionDays => Math.Max(1, (int)Math.Round(StaleRetention.TotalDays));

    /// <summary>Gets 磁盘缓存是否启用（目录不可写时为 false）。</summary>
    public bool Persistent => _filePath is not null;

    /// <summary>Gets 磁盘缓存文件完整路径，供健康检查展示。</summary>
    public string? FilePath => _filePath;

    /// <summary>Gets 磁盘缓存加载完成信号。</summary>
    public Task Ready => _ready.Task;

    public RatingCacheStats GetStats() => new(
        Interlocked.Read(ref _freshHits),
        Interlocked.Read(ref _staleHits),
        Interlocked.Read(ref _negativeHits),
        Interlocked.Read(ref _misses));

    internal void RecordMiss() => Interlocked.Increment(ref _misses);

    /// <summary>
    /// 等待磁盘缓存加载完成，最多等 <paramref name="timeout"/>。
    /// 超时不抛异常：调用方直接用当前内存里的数据继续即可（最坏就是走一次外部请求）。
    /// </summary>
    public async Task EnsureLoadedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loaded) != 0)
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await _ready.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 只是等超时了，不是请求被取消
            _logger.LogDebug("[Ratings] 磁盘缓存加载超过 {Timeout}ms，先按当前数据继续", timeout.TotalMilliseconds);
        }
    }

    /// <summary>取新鲜（未过期）缓存。</summary>
    public bool TryGet(string key, out RatingsResponse? value) => TryGet(key, null, out value);

    /// <summary>取新鲜（未过期且配置指纹一致）缓存。</summary>
    public bool TryGet(string key, string? expectedFingerprint, out RatingsResponse? value)
    {
        var now = DateTimeOffset.UtcNow;
        if (_items.TryGetValue(key, out var entry)
            && entry.ExpiresAt > now
            && (expectedFingerprint is null
                || string.Equals(entry.SourcesFingerprint, expectedFingerprint, StringComparison.Ordinal)))
        {
            entry.Touch(now);
            if (entry.IsNegative)
            {
                Interlocked.Increment(ref _negativeHits);
            }
            else
            {
                Interlocked.Increment(ref _freshHits);
            }

            value = entry.Value;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// 取过期但仍在保留期内的缓存。命中说明「有旧值可立刻渲染」，
    /// 调用方应同时触发一次后台刷新，不要阻塞当前请求。
    /// </summary>
    public bool TryGetStale(string key, out RatingsResponse? value, out DateTimeOffset fetchedAt)
        => TryGetStale(key, null, out value, out fetchedAt);

    /// <summary>
    /// 取过期或配置指纹已变更但仍在保留期内的非空缓存。
    /// </summary>
    public bool TryGetStale(
        string key,
        string? expectedFingerprint,
        out RatingsResponse? value,
        out DateTimeOffset fetchedAt)
    {
        var now = DateTimeOffset.UtcNow;
        if (_items.TryGetValue(key, out var entry)
            && !entry.IsNegative
            && entry.FetchedAt > now - StaleRetention)
        {
            var expired = entry.ExpiresAt <= now;
            var fingerprintChanged = expectedFingerprint is not null
                && !string.Equals(entry.SourcesFingerprint, expectedFingerprint, StringComparison.Ordinal);

            if (expired || fingerprintChanged)
            {
                entry.Touch(now);
                Interlocked.Increment(ref _staleHits);
                value = entry.Value;
                fetchedAt = entry.FetchedAt;
                return true;
            }
        }

        value = null;
        fetchedAt = default;
        return false;
    }

    public void Set(
        string key,
        RatingsResponse response,
        int minutes,
        string? sourcesFingerprint = null,
        bool persistToDisk = true)
    {
        if (minutes <= 0)
        {
            return;
        }

        // 后台补全与过期刷新会并发写同一个 key：晚到的旧数据（抓取时间更早）不许覆盖新数据
        if (_items.TryGetValue(key, out var existing)
            && !existing.IsNegative
            && existing.Value.FetchedAt > response.FetchedAt
            && string.Equals(existing.SourcesFingerprint, sourcesFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _items[key] = new RatingCacheEntry
        {
            Value = response,
            FetchedAt = now,
            ExpiresAt = now.AddMinutes(minutes),
            LastAccessedAt = now,
            SourcesFingerprint = sourcesFingerprint,
            IsNegative = false
        };

        TrimIfNeeded();
        if (persistToDisk)
        {
            MarkDirty();
        }
    }

    /// <summary>
    /// 写入短时内存负缓存（空结果）：不落盘，且不得覆盖已有非空缓存。
    /// </summary>
    public void SetNegative(string key, RatingsResponse response, int minutes, string? sourcesFingerprint = null)
    {
        if (minutes <= 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_items.TryGetValue(key, out var existing)
            && !existing.IsNegative
            && existing.Value.Ratings.Count > 0
            && existing.FetchedAt > now - StaleRetention)
        {
            return;
        }

        _items[key] = new RatingCacheEntry
        {
            Value = response,
            FetchedAt = now,
            ExpiresAt = now.AddMinutes(minutes),
            LastAccessedAt = now,
            SourcesFingerprint = sourcesFingerprint,
            IsNegative = true
        };

        TrimIfNeeded();
    }

    public int Clear()
    {
        var count = _items.Count;
        _items.Clear();
        MarkDirty();
        _logger.LogInformation("[Ratings] 缓存已清空，共 {Count} 条", count);
        return count;
    }

    /// <summary>
    /// 清理「过期且超过 stale 保留期」的条目与已过期负缓存，由定时任务周期调用。
    /// 注意：仅过期未超保留期的条目会被留下，用于详情页秒开。
    /// </summary>
    public int Prune()
    {
        var now = DateTimeOffset.UtcNow;
        var threshold = now - StaleRetention;
        var removed = 0;
        var persistentRemoved = 0;

        foreach (var kv in _items)
        {
            var expiredNegative = kv.Value.IsNegative && kv.Value.ExpiresAt <= now;
            var expiredRetention = kv.Value.FetchedAt <= threshold;

            if ((expiredNegative || expiredRetention) && _items.TryRemove(kv.Key, out _))
            {
                removed++;
                if (!kv.Value.IsNegative)
                {
                    persistentRemoved++;
                }
            }
        }

        if (persistentRemoved > 0)
        {
            MarkDirty();
        }

        return removed;
    }

    /// <summary>同步刷盘。仅用于 Dispose 与需要「落盘后再继续」的场景。</summary>
    public void Flush(bool force = true) => FlushAsync(force).GetAwaiter().GetResult();

    /// <summary>
    /// 异步刷盘：序列化与写文件都不占用请求线程。
    /// </summary>
    /// <param name="force">true 表示即使没有脏标记也写一次。</param>
    public async Task FlushAsync(bool force = true)
    {
        // 注意：这里不能判断 _disposed —— Dispose 路径本身就要靠这个调用落盘。
        // 但必须等磁盘数据加载完，否则会用「空的内存」覆盖掉磁盘上的缓存。
        if (_filePath is null || Volatile.Read(ref _loaded) == 0)
        {
            return;
        }

        // 先清脏标记再写盘：写盘期间若有新的 Set，会重新置脏，下一轮再写
        var wasDirty = Interlocked.Exchange(ref _dirty, 0) == 1;
        if (!wasDirty && !force)
        {
            return;
        }

        await _flushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var threshold = now - StaleRetention;
            var entries = new Dictionary<string, RatingCacheEntry>(_items.Count, StringComparer.Ordinal);
            foreach (var kv in _items)
            {
                if (kv.Value.IsNegative || kv.Value.FetchedAt <= threshold)
                {
                    continue;
                }

                entries[kv.Key] = kv.Value;
            }

            var envelope = new RatingCacheEnvelope
            {
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = RatingQuery.CacheSchemaVersion,
                SavedAt = now,
                Entries = entries
            };

            var temp = _filePath + ".tmp";

            await using (var stream = new FileStream(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, envelope, JsonOptions).ConfigureAwait(false);
            }

            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _dirty, 1);
            _logger.LogWarning(ex, "[Ratings] 缓存写盘失败");
        }
        finally
        {
            _flushGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _debounceTimer?.Dispose();
        _flushTimer?.Dispose();

        // 加载还没结束就要退出：先等它把磁盘数据读进来。
        // 否则 Flush 会因为「未加载」直接跳过（丢新数据），或者用空内存覆盖磁盘。
        if (_filePath is not null && Volatile.Read(ref _loaded) == 0)
        {
            try
            {
                _ready.Task.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // LoadAsync 内部已兜底，这里只是别让关闭流程抛异常
            }
        }

        if (Volatile.Read(ref _dirty) != 0)
        {
            Flush(force: true);
        }

        // 不 Dispose _flushGate：可能仍有挂起的 FlushAsync，SemaphoreSlim 无原生句柄，交给 GC 即可
    }

    private async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(_filePath!))
            {
                return;
            }

            var fileInfo = new FileInfo(_filePath!);
            if (fileInfo.Length == 0)
            {
                return;
            }

            await using var stream = new FileStream(
                _filePath!,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            JsonElement entriesElement;
            var isLegacyFlat = false;
            if (root.TryGetProperty("formatVersion", out _)
                && root.TryGetProperty("entries", out var nested)
                && nested.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("schemaVersion", out var schemaProp)
                    && schemaProp.ValueKind == JsonValueKind.String
                    && !string.Equals(schemaProp.GetString(), RatingQuery.CacheSchemaVersion, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "[Ratings] 磁盘缓存结构版本已变更（{Old} → {Current}），将从空缓存重建",
                        schemaProp.GetString(),
                        RatingQuery.CacheSchemaVersion);
                    return;
                }

                entriesElement = nested;
            }
            else
            {
                isLegacyFlat = true;
                entriesElement = root;
            }

            var threshold = DateTimeOffset.UtcNow - StaleRetention;
            var restored = 0;
            var skipped = 0;

            foreach (var prop in entriesElement.EnumerateObject())
            {
                if (isLegacyFlat && IsLegacyVersionedKey(prop.Name))
                {
                    skipped++;
                    continue;
                }

                RatingCacheEntry? entry;
                try
                {
                    entry = prop.Value.Deserialize<RatingCacheEntry>(JsonOptions);
                }
                catch (JsonException)
                {
                    skipped++;
                    continue;
                }

                // 缓存文件可能被改坏/被旧版本写过：结构不全的条目直接丢弃，不要让 null 流进业务层
                if (entry?.Value?.Ratings is null || entry.FetchedAt <= threshold)
                {
                    skipped++;
                    continue;
                }

                if (entry.LastAccessedAt == default)
                {
                    entry.LastAccessedAt = entry.FetchedAt;
                }

                // 用 TryAdd 而不是索引赋值：加载期间如果已经有新数据进来，不能被磁盘旧值覆盖
                if (_items.TryAdd(prop.Name, entry))
                {
                    restored++;
                }
            }

            TrimIfNeeded();
            _logger.LogInformation("[Ratings] 已从磁盘恢复 {Restored} 条评分缓存（跳过 {Skipped} 条）", restored, skipped);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "[Ratings] 磁盘缓存文件已损坏，将备份为 .corrupt 并以空缓存启动");
            QuarantineCorruptFile();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Ratings] 读取磁盘缓存失败，将以空缓存启动");
        }
        finally
        {
            Interlocked.Exchange(ref _loaded, 1);
            _ready.TrySetResult(true);
        }
    }

    private void QuarantineCorruptFile()
    {
        if (_filePath is null)
        {
            return;
        }

        try
        {
            if (File.Exists(_filePath))
            {
                File.Move(_filePath, _filePath + ".corrupt", overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Ratings] 隔离损坏缓存文件失败");
        }
    }

    private static bool IsLegacyVersionedKey(string key)
    {
        if (key.Length < 4 || key[0] != 'v' || !char.IsAsciiDigit(key[1]))
        {
            return false;
        }

        var pipe = key.IndexOf('|');
        return pipe > 2 && key.IndexOf('.', 1, pipe - 1) > 0;
    }

    private void MarkDirty()
    {
        if (Interlocked.Exchange(ref _dirty, 1) == 0 && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _debounceTimer?.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void TrimIfNeeded()
    {
        var limit = MaxEntries;
        if (_items.Count <= limit)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var target = Math.Max(1, (int)(limit * 0.9));
            var toRemove = _items.Count - target;
            if (toRemove <= 0)
            {
                return;
            }

            var candidates = _items
                .Select(pair => (pair.Key, pair.Value.IsNegative, LastTicks: pair.Value.EffectiveLastAccessedTicks))
                .OrderBy(item => item.IsNegative ? 0 : 1)
                .ThenBy(item => item.LastTicks)
                .Take(toRemove)
                .ToArray();

            var persistentRemoved = 0;
            foreach (var item in candidates)
            {
                if (_items.TryRemove(item.Key, out var removedEntry) && !removedEntry.IsNegative)
                {
                    persistentRemoved++;
                }
            }

            if (persistentRemoved > 0)
            {
                MarkDirty();
            }
        }
        finally
        {
            Volatile.Write(ref _trimming, 0);
        }
    }
}

/// <summary>
/// 数据源健康度：连续失败超过阈值后进入冷却期，避免拖慢每个详情页的响应。
/// </summary>
public sealed class SourceHealth
{
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    private sealed class State
    {
        public int Failures;
        public DateTimeOffset CooldownUntil = DateTimeOffset.MinValue;
    }

    public bool IsAvailable(string source)
    {
        return !_states.TryGetValue(source, out var state) || state.CooldownUntil <= DateTimeOffset.UtcNow;
    }

    public void Report(string source, bool success, int threshold, int cooldownMinutes, ILogger logger)
    {
        var state = _states.GetOrAdd(source, _ => new State());
        lock (state)
        {
            if (success)
            {
                if (state.Failures > 0)
                {
                    logger.LogInformation("[Ratings] {Source} 恢复正常", source);
                }

                state.Failures = 0;
                state.CooldownUntil = DateTimeOffset.MinValue;
                return;
            }

            state.Failures++;
            if (state.Failures >= Math.Max(1, threshold))
            {
                state.CooldownUntil = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, cooldownMinutes));
                logger.LogWarning(
                    "[Ratings] {Source} 连续失败 {Failures} 次，冷却 {Minutes} 分钟",
                    source, state.Failures, cooldownMinutes);
            }
        }
    }

    public IReadOnlyDictionary<string, string> Snapshot()
    {
        var now = DateTimeOffset.UtcNow;
        return _states.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.CooldownUntil > now
                ? $"cooldown until {kv.Value.CooldownUntil:HH:mm:ss}"
                : $"{kv.Value.Failures} consecutive failures");
    }
}
