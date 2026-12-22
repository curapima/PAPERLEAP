using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidNetworkTests
{
    [Theory]
    [InlineData("komiic-cn", "https://public.komiic.com/comics/cover.jpg", true)]
    [InlineData("komiic-cn", "https://public.komiic.com/comics/cover.jpg?sig=123", false)]
    [InlineData("komiic-cn", "https://public.komiic.com/api/image/123", false)]
    [InlineData("komiic-cn", "https://public.komiic.com.example.org/comics/a", false)]
    [InlineData("komiic", "https://public.komiic.com/comics/cover.jpg", false)]
    public void ChinaCovers_OnlyMirrorUnsignedPublicImages(string source, string address, bool mirror)
    {
        var routes = AccountSettings.CoverRoutes(source, new Uri(address)).ToArray();
        Assert.Equal(address, routes[^1].AbsoluteUri);
        Assert.Equal(mirror ? 2 : 1, routes.Length);
        if (mirror) Assert.Equal("https://public.komiic.cc/comics/cover.jpg", routes[0].AbsoluteUri);
    }

    [Fact]
    public void Updates_RequireStableUploadedAndroidAssetAndUseFixedOrigin()
    {
        var release = AndroidRelease.Parse("""
        [
          {"draft":false,"prerelease":false,"tag_name":"v9.1.0","assets":[{"name":"PAPERLEAP.exe"}]},
          {"draft":true,"prerelease":false,"tag_name":"9.0.0"},
          {"draft":false,"prerelease":true,"tag_name":"8.0.0"},
          {"draft":false,"prerelease":false,"tag_name":"v1.2.9/../oops","assets":[]},
          {"draft":false,"prerelease":false,"tag_name":"v5.0.0","assets":[{"name":"PAPERLEAP.apk","state":"new"}]},
          {"draft":false,"prerelease":false,"tag_name":"v1.2.3","assets":[
            {"name":"PAPERLEAP.apk","state":"uploaded","size":4589,"browser_download_url":"https://example.invalid/"}]}
        ]
        """);
        Assert.NotNull(release);
        Assert.Equal(new Version(1, 2, 3), release.Version);
        Assert.Equal("https://github.com/curapima/PAPERLEAP/releases/download/v1.2.3/PAPERLEAP.apk", release.Download);
        Assert.Null(AndroidRelease.Parse("[]"));
    }

    [Theory]
    [InlineData("http://example.org/")]
    [InlineData("https://secret@example.org/")]
    [InlineData("https://example.org/query?token=hidden")]
    [InlineData("https://example.org/#frag")]
    [InlineData("file:///book")]
    public void CustomSource_RejectsUnsafeEndpoints(string endpoint) =>
        Assert.Throws<ArgumentException>(() => new RemoteSource("Source", endpoint));

    [Fact]
    public async Task CustomSource_PostsV1AndMapsChapterGroupAndPageHeaders()
    {
        using var client = new RemoteSource("Source", "https://example.org/v1", new Fixture());
        var search = await client.SearchAsync("test", 2, 5, default);
        Assert.Equal("Book", search.Comics.Single().Title);
        Assert.True(search.HasMore);
        var chapters = await client.GetChaptersAsync("1", default);
        Assert.Equal("章节", chapters.Single().Group);
        var page = Assert.Single(await client.GetPagesAsync("1", "a", default));
        Assert.Equal("https://example.org/", page.Headers!["Referer"]);
        Assert.Null(page.Encryption);
        Assert.Null(page.OfflineKey);
        Assert.Equal(1200, page.Width);
    }

    [Fact]
    public async Task CustomSource_DoesNotAcceptPageCredentials()
    {
        using var client = new RemoteSource("Source", "https://example.org/v1", new Fixture());
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetPagesAsync("1", "bad", default));
    }

    private sealed class Fixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(new Uri("https://example.org/v1"), request.RequestUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Null(request.Headers.Authorization);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = payload.RootElement;
            Assert.Equal(1, body.GetProperty("version").GetInt32());
            var json = body.GetProperty("action").GetString() switch
            {
                "search" when body.GetProperty("keyword").GetString() == "test" && body.GetProperty("offset").GetInt32() == 2
                    => """{"comics":[{"id":"1","title":"Book"}],"hasMore":true}""",
                "chapters" when body.GetProperty("comicId").GetString() == "1"
                    => """{"chapters":[{"id":"a","title":"Ch 1"}]}""",
                "pages" when body.GetProperty("chapterId").GetString() == "a"
                    => """{"pages":[{"id":"a.1","url":"https://cdn.invalid/1","width":1200,"offlineKey":"x","headers":{"Referer":"https://example.org/"}}]}""",
                "pages" => """{"pages":[{"id":"a.1","url":"https://cdn.invalid/1","headers":{"Cookie":"x"}}]}""",
                _ => throw new InvalidOperationException()
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
