using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Zaimanhua;
using static PAPERLEAP.Tests.OnlineSourceTests;

namespace PAPERLEAP.Tests;

public sealed class AdditionalSourceTests
{
    [Fact]
    public async Task CopySearchEscapesKeywordsAndUsesServerTotal()
    {
        using var source = new CopyMangaSource(new HttpClient(new StubHandler((r, _) =>
        {
            Assert.Contains("q=a%26b", r.RequestUri!.AbsoluteUri);
            Assert.Contains("offset=20", r.RequestUri.Query);
            Assert.False(r.Headers.Contains("Authorization"));
            return Task.FromResult(Json("""{"code":200,"results":{"list":[{"path_word":"a","name":"A"}],"total":21}}"""));
        })));
        var result = await source.SearchAsync("a&b", 20, 20, default);
        Assert.Equal("a", Assert.Single(result.Comics).Id);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task CopyChaptersFetchBeyond500AndKeepAllGroupsInReadingOrder()
    {
        var requests = new List<string>();
        using var source = new CopyMangaSource(new HttpClient(new StubHandler((r, _) =>
        {
            var uri = r.RequestUri!.ToString();
            requests.Add(uri);
            if (uri.Contains("comic2/")) return Task.FromResult(Json("""{"code":200,"results":{"groups":{"book":{"path_word":"book","name":"单行本"},"default":{"path_word":"default","name":"默认"}}}}"""));
            if (uri.Contains("/book/")) return Task.FromResult(Json("""{"code":200,"results":{"list":[{"uuid":"b","name":"卷1","ordered":1}],"total":1}}"""));
            var start = uri.Contains("offset=500") ? 500 : 0;
            var size = start == 0 ? 500 : 1;
            return Task.FromResult(Json(JsonSerializer.Serialize(new { code = 200, results = new
            {
                list = Enumerable.Range(start, size).Reverse().Select(i => new { uuid = i.ToString(), name = "章" + i, ordered = i }), total = 501
            } })));
        })));
        var chapters = await source.GetChaptersAsync("c", default);
        Assert.Equal(502, chapters.Count);
        Assert.Equal("0", chapters[0].Id);
        Assert.Equal("500", chapters[500].Id);
        Assert.Equal("单行本", chapters[501].Group);
        Assert.Contains(requests, p => p.Contains("offset=500"));
    }

    [Fact]
    public async Task CopyRejectsRepeatedPaginationInsteadOfHangingOrTruncating()
    {
        using var source = new CopyMangaSource(new HttpClient(new StubHandler((r, _) => Task.FromResult(Json(
            r.RequestUri!.AbsolutePath.Contains("comic2/")
                ? """{"code":200,"results":{"groups":{"default":{}}}}"""
                : """{"code":200,"results":{"list":[{"uuid":"a","name":"章1"}],"total":600}}""")))));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.GetChaptersAsync("c", default));
        Assert.Contains("重复", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageOrderAndApiOnlyCredentialsSurviveConfiguredEndpoint(bool zai)
    {
        using JsonComicSource source = zai
            ? new ZaimanhuaSource(new HttpClient(new StubHandler(Respond)))
            : new CopyMangaSource(new HttpClient(new StubHandler(Respond)));
        source.Configure(new("https://example.test/custom/api", "test-token"));
        var pages = await source.GetPagesAsync("c", "ch", default);
        Assert.Equal(new[] { "https://cdn.test/9.webp", "https://cdn.test/1.webp" }, pages.Select(p => p.Url.ToString()));
        Assert.All(pages, p => Assert.False(p.Headers!.ContainsKey("Authorization")));
        Task<HttpResponseMessage> Respond(HttpRequestMessage r, CancellationToken _)
        {
            Assert.StartsWith("https://example.test/custom/api/", r.RequestUri!.ToString());
            Assert.Equal((zai ? "Bearer" : "Token") + " test-token", r.Headers.GetValues("Authorization").Single());
            return Task.FromResult(Json(zai
                ? """{"errno":0,"data":{"data":{"canRead":true,"page_url":["https://cdn.test/9.webp","https://cdn.test/1.webp"]}}}"""
                : """{"code":200,"results":{"chapter":{"contents":[{"url":"https://cdn.test/9.webp"},{"url":"https://cdn.test/1.webp"}]}}}"""));
        }
    }

    [Fact]
    public async Task ZaiPopularUsesItsDistinctSchemaAndStopsAtTotal()
    {
        using var source = new ZaimanhuaSource(new HttpClient(new StubHandler((r, _) =>
        {
            Assert.Contains("sortType=2", r.RequestUri!.Query);
            return Task.FromResult(Json("""{"errno":0,"data":{"comicList":[{"id":1,"name":"A"}],"totalNum":1}}"""));
        })));
        var result = await source.SearchAsync("", 0, 20, default);
        Assert.Equal("A", Assert.Single(result.Comics).Title);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task ZaiNonAlignedOffsetReadsAcrossPagesWithoutRepeating()
    {
        using var source = new ZaimanhuaSource(new HttpClient(new StubHandler((r, _) => Task.FromResult(Json(
            r.RequestUri!.Query.Contains("page=1")
                ? """{"errno":0,"data":{"list":[{"id":1,"title":"A"},{"id":2,"title":"B"}],"total":4}}"""
                : """{"errno":0,"data":{"list":[{"id":3,"title":"C"},{"id":4,"title":"D"}],"total":4}}""")))));
        var result = await source.SearchAsync("test", 1, 2, default);
        Assert.Equal(new[] { "2", "3" }, result.Comics.Select(c => c.Id));
        Assert.True(result.HasMore);
    }

    [Fact]
    public async Task ZaiAllGroupsAreSortedWithoutInterleaving()
    {
        using var source = new ZaimanhuaSource(new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(
            """{"errno":0,"data":{"data":{"chapters":[{"title":"连载","data":[{"chapter_id":10,"chapter_title":"十","chapter_order":10},{"chapter_id":2,"chapter_title":"二","chapter_order":2}]},{"title":"番外","data":[{"chapter_id":50,"chapter_title":"番外","chapter_order":1}]}]}}}""")))));
        var chapters = await source.GetChaptersAsync("1", default);
        Assert.Equal(new[] { "2", "10", "50" }, chapters.Select(c => c.Id));
        Assert.Equal(new[] { "连载", "连载", "番外" }, chapters.Select(c => c.Group));
    }

    [Fact]
    public async Task ZaiDeniedChapterReportsPermissionsEvenWhenImageArrayExists()
    {
        using var source = new ZaimanhuaSource(new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(
            """{"errno":0,"data":{"data":{"canRead":false,"page_url":["https://cdn.test/a.jpg"]}}}""")))));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.GetPagesAsync("1", "2", default));
        Assert.Contains("权限", error.Message);
    }

    [Theory]
    [InlineData("{\"code\":400,\"message\":\"bad\"}")]
    [InlineData("<html>challenge</html>")]
    [InlineData("{\"code\":200,\"results\":{}}")]
    public async Task InvalidResponsesAreNotSuccessfulEmptySearches(string body)
    {
        using var source = new CopyMangaSource(new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(body)))));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchAsync("", 0, 20, default));
    }

    [Fact]
    public async Task SourceCancellationReachesHttpHandler()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new CopyMangaSource(new HttpClient(new StubHandler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Json("{}");
        })));
        var task = source.SearchAsync("", 0, 20, cts.Token);
        await started.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Theory]
    [InlineData("http://example.test", "")]
    [InlineData("https://user:pass@example.test", "")]
    [InlineData("https://example.test/?key=1", "")]
    [InlineData("https://example.test/", "bad\r\nHeader: value")]
    public void InvalidSettingsDoNotReplaceWorkingConfiguration(string endpoint, string token)
    {
        using var source = new CopyMangaSource();
        var before = source.Settings;
        Assert.Throws<ArgumentException>(() => source.Configure(new(endpoint, token)));
        Assert.Equal(before, source.Settings);
    }

    [Fact]
    public void ConnectionSettingsAreEncryptedAndIsolatedBySource()
    {
        using var folder = new TestFolder();
        var store = new SourceSettingsStore(folder.Path);
        var settings = new SourceConnectionSettings("https://example.test/api/", "Token test-secret-123");
        store.Save("copymanga", settings);
        Assert.Equal(settings, new SourceSettingsStore(folder.Path).Load("copymanga"));
        Assert.Null(store.Load("zaimanhua"));
        var file = Assert.Single(Directory.GetFiles(folder.Path));
        Assert.DoesNotContain("test-secret-123", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        store.Save("copymanga", settings with { Authorization = "" });
        Assert.Equal("", store.Load("copymanga")!.Authorization);
        File.WriteAllText(file, "corrupt");
        Assert.Throws<InvalidDataException>(() => store.Load("copymanga"));
    }
}
