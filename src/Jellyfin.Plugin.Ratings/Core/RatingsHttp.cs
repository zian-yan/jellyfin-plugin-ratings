using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ratings.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Core;

/// <summary>统一的 HTTP 结果，避免各数据源重复处理异常分支。</summary>
public readonly record struct HttpResult(int Status, string Body, string? Error)
{
    public bool Ok => Status >= 200 && Status < 300;

    public bool TransportFailed => Status == 0;
}

/// <summary>
/// 服务端 HTTP 封装。原用户脚本依赖 GM_xmlhttpRequest + 公共 CORS 代理，
/// 迁到服务端后不再需要代理；仅在配置了 HttpProxy 时走显式代理（应对区域限制）。
/// </summary>
public sealed class RatingsHttp : IDisposable
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    /// <summary>TCP 建连超时。与「整体请求超时」无关，后者由 CancellationToken 控制。</summary>
    private const int ConnectTimeoutSeconds = 5;

    /// <summary>单次外部响应体最大读取字节数（2 MB），避免抓取异常页面导致内存飙升。</summary>
    public const int DefaultMaxResponseBytes = 2 * 1024 * 1024;

    /// <summary>切换代理后延迟释放旧客户端的等待时长（覆盖最长单次请求 60s 超时）。</summary>
    private static readonly TimeSpan RetiredClientGracePeriod = TimeSpan.FromSeconds(65);

    private readonly object _clientLock = new();
    private readonly List<HttpClient> _retiredClients = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Func<string, HttpMessageHandler>? _handlerFactory;
    private readonly int _maxResponseBytes;
    private readonly ILogger<RatingsHttp> _logger;
    private ClientHolder? _current;
    private int _disposed;

    private sealed class ClientHolder
    {
        public required string Proxy { get; init; }

        public required HttpClient Client { get; init; }
    }

    public RatingsHttp(ILogger<RatingsHttp> logger)
        : this(logger, null, DefaultMaxResponseBytes)
    {
    }

    internal RatingsHttp(
        ILogger<RatingsHttp> logger,
        Func<string, HttpMessageHandler>? handlerFactory,
        int maxResponseBytes = DefaultMaxResponseBytes)
    {
        _logger = logger;
        _handlerFactory = handlerFactory;
        _maxResponseBytes = Math.Max(1024, maxResponseBytes);
    }

    internal string? CurrentProxy
    {
        get
        {
            lock (_clientLock)
            {
                return _current?.Proxy;
            }
        }
    }

    internal int RetiredClientCount
    {
        get
        {
            lock (_clientLock)
            {
                return _retiredClients.Count;
            }
        }
    }

    /// <summary>
    /// 仅保留当前生效代理对应的单一 HttpClient 实例。
    /// 代理地址变更时原子切换，并将旧客户端放入延迟释放队列，避免历史代理实例永久堆积。
    /// </summary>
    private HttpClient GetClient(PluginConfiguration config)
    {
        var proxy = config.HttpProxy?.Trim() ?? string.Empty;

        var current = Volatile.Read(ref _current);
        if (current is not null && string.Equals(current.Proxy, proxy, StringComparison.OrdinalIgnoreCase))
        {
            return current.Client;
        }

        HttpClient? retired = null;
        HttpClient active;
        lock (_clientLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RatingsHttp));
            }

            if (_current is not null && string.Equals(_current.Proxy, proxy, StringComparison.OrdinalIgnoreCase))
            {
                return _current.Client;
            }

            var nextClient = CreateClient(proxy);
            retired = _current?.Client;
            if (retired is not null)
            {
                _retiredClients.Add(retired);
            }

            _current = new ClientHolder
            {
                Proxy = proxy,
                Client = nextClient
            };
            active = nextClient;
        }

        if (retired is not null)
        {
            ScheduleRetireDispose(retired);
        }

        return active;
    }

    private HttpClient CreateClient(string proxy)
    {
        HttpMessageHandler handler;
        if (_handlerFactory is not null)
        {
            handler = _handlerFactory(proxy);
        }
        else
        {
            var sockets = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                EnableMultipleHttp2Connections = true,
                MaxConnectionsPerServer = 16,
                ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds)
            };

            if (!string.IsNullOrEmpty(proxy))
            {
                try
                {
                    sockets.Proxy = new WebProxy(proxy);
                    sockets.UseProxy = true;
                }
                catch (UriFormatException ex)
                {
                    _logger.LogWarning(ex, "[Ratings] 代理地址无效，已回退直连: {Proxy}", LogText.Clean(proxy));
                }
            }

            handler = sockets;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private void ScheduleRetireDispose(HttpClient retired)
    {
        var token = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RetiredClientGracePeriod, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            bool shouldDispose;
            lock (_clientLock)
            {
                shouldDispose = _retiredClients.Remove(retired);
            }

            if (shouldDispose)
            {
                try
                {
                    retired.Dispose();
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    public Task<HttpResult> GetAsync(
        string url,
        PluginConfiguration config,
        ILogger logger,
        IDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, url, null, config, logger, headers, cancellationToken);

    public Task<HttpResult> PostJsonAsync(
        string url,
        string jsonBody,
        PluginConfiguration config,
        ILogger logger,
        IDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json"
        };
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        return SendAsync(HttpMethod.Post, url, jsonBody, config, logger, merged, cancellationToken);
    }

    private async Task<HttpResult> SendAsync(
        HttpMethod method,
        string url,
        string? body,
        PluginConfiguration config,
        ILogger logger,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 2, 60));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json,text/html;q=0.9,*/*;q=0.8");

        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        try
        {
            var client = GetClient(config);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            var status = (int)response.StatusCode;
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > _maxResponseBytes)
            {
                logger.LogWarning(
                    "[Ratings] 响应体超过上限 ({Length} > {Limit} 字节): {Host}{Path}",
                    contentLength.Value,
                    _maxResponseBytes,
                    SafeHost(url),
                    SafePath(url));
                return new HttpResult(0, string.Empty, "response too large");
            }

            var (text, tooLarge) = await ReadBoundedStringAsync(response.Content, cts.Token).ConfigureAwait(false);
            if (tooLarge)
            {
                logger.LogWarning(
                    "[Ratings] 响应体流式读取超过上限 ({Limit} 字节): {Host}{Path}",
                    _maxResponseBytes,
                    SafeHost(url),
                    SafePath(url));
                return new HttpResult(0, string.Empty, "response too large");
            }

            if (status is >= 300 and < 400)
            {
                logger.LogDebug("[Ratings] {Host} 返回 {Status}（已跟随重定向）", SafeHost(url), status);
            }

            return new HttpResult(status, text, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("[Ratings] 请求超时 {Seconds}s: {Host}{Path}", timeout.TotalSeconds, SafeHost(url), SafePath(url));
            return new HttpResult(0, string.Empty, "timeout");
        }
        catch (OperationCanceledException)
        {
            return new HttpResult(0, string.Empty, "cancelled");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "[Ratings] 请求失败: {Host}{Path}", SafeHost(url), SafePath(url));
            return new HttpResult(0, string.Empty, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Ratings] 未预期错误: {Host}{Path}", SafeHost(url), SafePath(url));
            return new HttpResult(0, string.Empty, ex.Message);
        }
    }

    private async Task<(string Text, bool TooLarge)> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > _maxResponseBytes)
            {
                return (string.Empty, true);
            }

            memory.Write(buffer, 0, read);
        }

        if (total == 0)
        {
            return (string.Empty, false);
        }

        var encoding = ResolveEncoding(content.Headers.ContentType?.CharSet);
        return (encoding.GetString(memory.GetBuffer(), 0, (int)memory.Length), false);
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charset.Trim().Trim('"'));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>日志里只保留域名与路径，避免把 apikey 查询串打进日志。</summary>
    private static string SafeHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "?";

    private static string SafePath(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            return string.Empty;
        }

        var path = u.AbsolutePath;
        var query = u.Query;
        if (string.IsNullOrEmpty(query))
        {
            return path;
        }

        // 查询串里去掉疑似密钥字段
        var parts = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (var part in parts)
        {
            var name = part.Split('=', 2)[0];
            if (name.Contains("key", StringComparison.OrdinalIgnoreCase)
                || name.Contains("token", StringComparison.OrdinalIgnoreCase)
                || name.Contains("apikey", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(name + "=***");
            }
            else
            {
                kept.Add(part);
            }
        }

        return path + "?" + string.Join('&', kept);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }

        List<HttpClient> toDispose;
        lock (_clientLock)
        {
            toDispose = new List<HttpClient>(_retiredClients);
            _retiredClients.Clear();
            if (_current is not null)
            {
                toDispose.Add(_current.Client);
                _current = null;
            }
        }

        foreach (var client in toDispose)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
            }
        }

        _disposeCts.Dispose();
    }
}
