using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Ratings.Api;
using Jellyfin.Plugin.Ratings.Core;
using Jellyfin.Plugin.Ratings.Sources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Ratings.Tests;

/// <summary>
/// 嵌入资源（logo / 客户端脚本）与配置接口的契约测试。
/// 控制器不依赖库管理器，因此这两个动作可以脱离 Jellyfin 实例直接调用。
/// </summary>
public class EmbeddedAssetTests
{
    private static RatingsController CreateController()
        => new(null!, null!, new RequestThrottle(), NullLogger<RatingsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    [Fact]
    public void ServesEmbeddedLogo()
    {
        var result = CreateController().GetLogo("douban");

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", file.ContentType);
        Assert.True(file.FileContents.Length > 500, "logo 字节数异常，可能是嵌入资源没打进去");
    }

    [Theory]
    [InlineData("../appsettings")]
    [InlineData("..\\appsettings")]
    [InlineData("a/b")]
    [InlineData("logo.png")]
    public void RejectsUnsafeLogoName(string name)
    {
        var result = CreateController().GetLogo(name);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void UnknownLogoReturnsNotFound()
    {
        var result = CreateController().GetLogo("not_a_logo");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void ServesClientScriptFromEmbeddedResource()
    {
        var controller = CreateController();
        var result = controller.GetClientScript();

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("application/javascript; charset=utf-8", file.ContentType);
        Assert.Equal("public, max-age=300", controller.Response.Headers["Cache-Control"].ToString());

        var script = Encoding.UTF8.GetString(file.FileContents);
        Assert.Contains("__jellyfinRatingsLoaded", script);
    }

    [Fact]
    public void VersionedClientScriptUsesImmutableCacheControl()
    {
        var controller = CreateController();
        var result = controller.GetClientScript("1.2.4");

        var file = Assert.IsType<FileContentResult>(result);
        Assert.True(file.FileContents.Length > 100);
        Assert.Equal("public, max-age=604800, immutable", controller.Response.Headers["Cache-Control"].ToString());
    }

    [Fact]
    public async Task ClearCacheEndpointClearsMemoryAndPersistsEmptyFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jfr-clear-" + Guid.NewGuid().ToString("N"));
        var paths = new FakeApplicationPaths(directory);
        try
        {
            using var http = new RatingsHttp(NullLogger<RatingsHttp>.Instance);
            using var cache = new RatingCache(paths, NullLogger<RatingCache>.Instance);
            await cache.EnsureLoadedAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            var wikidata = new WikidataHelper(http);
            using var aggregator = new RatingAggregator(http, cache, new SourceHealth(), wikidata, NullLogger<RatingAggregator>.Instance);

            cache.Set("s1|movie|550|-|-|-", new RatingsResponse
            {
                Title = "Fight Club",
                Ratings = { RatingEntry.Create("IMDb", "IMDb", 8.8, 10) }
            }, 60);
            await cache.FlushAsync(force: true);
            Assert.Equal(1, cache.Count);

            var controller = new RatingsController(null!, aggregator, new RequestThrottle(), NullLogger<RatingsController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var result = await controller.ClearCache(CancellationToken.None);
            var file = Assert.IsType<FileContentResult>(result);
            var json = Encoding.UTF8.GetString(file.FileContents);
            Assert.Contains("\"cleared\":1", json);
            Assert.Equal(0, cache.Count);

            using var reopened = new RatingCache(paths, NullLogger<RatingCache>.Instance);
            await reopened.EnsureLoadedAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            Assert.Equal(0, reopened.Count);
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
    public void ClientConfigExposesNoSecrets()
    {
        var result = CreateController().GetClientConfig();

        var content = Assert.IsType<ContentResult>(result);
        var json = content.Content!;

        Assert.Contains("hideBuiltInRatings", json);
        Assert.DoesNotContain("ApiKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apikey", json, StringComparison.OrdinalIgnoreCase);

        var dto = JsonSerializer.Deserialize<ClientConfigDto>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(dto);
        Assert.True(dto!.MaxRatingsPerItem > 0);
    }
}
