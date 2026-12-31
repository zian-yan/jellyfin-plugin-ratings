using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ratings.Sources;

/// <summary>
/// 认证角标：烂番茄「新鲜认证 / 观众好评认证」与 Metacritic「必看」标记。
/// 这三项不产生数值评分，只输出 badges，由前端替换对应 logo 图标。
/// </summary>
public sealed partial class CertificationsSource : IRatingSource
{
    public string Key => "certifications";

    public int Order => 200;

    public bool IsEnabled(PluginConfiguration config) => config.EnableCertifications;

    public async Task<SourceResult> FetchAsync(RatingQuery query, SourceContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.ImdbId))
        {
            return SourceResult.Empty();
        }

        var result = new SourceResult();
        var imdbId = query.ImdbId!;

        var rtTask = FetchRottenTomatoesBadgesAsync(imdbId, context, cancellationToken);
        var mcTask = FetchMetacriticBadgeAsync(imdbId, context, cancellationToken);

        var badgeGroups = await Task.WhenAll(rtTask, mcTask).ConfigureAwait(false);
        foreach (var group in badgeGroups)
        {
            foreach (var badge in group)
            {
                if (!result.Badges.Contains(badge))
                {
                    result.Badges.Add(badge);
                }
            }
        }

        return result;
    }

    private async Task<List<string>> FetchRottenTomatoesBadgesAsync(
        string imdbId,
        SourceContext context,
        CancellationToken ct)
    {
        var badges = new List<string>(2);
        var rtId = await context.Wikidata.GetRottenTomatoesIdAsync(imdbId, context.Config, context.Logger, ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(rtId))
        {
            return badges;
        }

        var target = rtId!.Trim();
        string url;

        if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            // Wikidata 是公开可编辑的数据源，不能把它返回的值当成任意 URL 去请求：
            // 否则任何人给某部片挂一个 http://内网地址 的 P1258 就能让服务器发起 SSRF。
            if (!Uri.TryCreate(target, UriKind.Absolute, out var candidate)
                || !string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !IsRottenTomatoesHost(candidate.Host))
            {
                context.Logger.LogDebug("[Ratings] 忽略非 rottentomatoes.com 的 RT 链接: {Host}", candidate?.Host ?? "-");
                return badges;
            }

            url = candidate.ToString();
        }
        else
        {
            url = "https://www.rottentomatoes.com/" + target.TrimStart('/');
        }

        var page = await context.Http.GetAsync(url, context.Config, context.Logger, null, ct).ConfigureAwait(false);
        if (!page.Ok)
        {
            return badges;
        }

        var script = ScorecardRegex().Match(page.Body);
        if (!script.Success)
        {
            return badges;
        }

        var json = script.Groups[1].Value;

        if (json.Contains("\"certified\":true", StringComparison.Ordinal)
            && json.Contains("criticsScore", StringComparison.Ordinal))
        {
            badges.Add("tomatoes_certified");
        }

        if (json.Contains("POSITIVE\",\"certified\":true", StringComparison.Ordinal))
        {
            badges.Add("audience_certified");
        }

        return badges;
    }

    private async Task<List<string>> FetchMetacriticBadgeAsync(
        string imdbId,
        SourceContext context,
        CancellationToken ct)
    {
        var badges = new List<string>(1);
        var url = $"https://www.imdb.com/title/{imdbId}/criticreviews";
        var page = await context.Http.GetAsync(url, context.Config, context.Logger, null, ct).ConfigureAwait(false);
        if (!page.Ok)
        {
            return badges;
        }

        // 原脚本用 DOMParser 取 critic-reviews-title 下的两个数字：Metascore 与影评数
        var block = CriticBlockRegex().Match(page.Body);
        if (!block.Success)
        {
            return badges;
        }

        var numbers = NumberRegex().Matches(block.Groups[1].Value);
        if (numbers.Count < 2)
        {
            return badges;
        }

        var metascore = ParseInt(numbers[0].Value);
        var reviewCount = ParseInt(numbers[1].Value);

        if (metascore > 80 && reviewCount > 14)
        {
            badges.Add("metacritic_must_see");
        }

        return badges;
    }

    private static int ParseInt(string raw)
        => int.TryParse(new string(Array.FindAll(raw.ToCharArray(), char.IsDigit)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    private static bool IsRottenTomatoesHost(string host)
        => host.Equals("rottentomatoes.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".rottentomatoes.com", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("<script\\s+id=\"media-scorecard-json\"[^>]*>([\\s\\S]*?)</script>", RegexOptions.Compiled)]
    private static partial Regex ScorecardRegex();

    [GeneratedRegex("data-testid=\"critic-reviews-title\"([\\s\\S]{0,600})", RegexOptions.Compiled)]
    private static partial Regex CriticBlockRegex();

    [GeneratedRegex("\\d[\\d,]*(?:\\.\\d+)?", RegexOptions.Compiled)]
    private static partial Regex NumberRegex();
}
