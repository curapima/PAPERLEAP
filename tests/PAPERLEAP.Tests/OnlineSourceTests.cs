using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.Komiic;

namespace PAPERLEAP.Tests;

public sealed class OnlineSourceTests
{
    [Theory]
    [InlineData(false, "https://komiic.com/")]
    [InlineData(true, "https://komiic.cc/")]
    public async Task SearchUsesVariablesAndSlicesSourceResults(bool china, string website)
    {
        using var handler = new StubHandler(async (request, token) =>
        {
            Assert.Equal(website + "api/query", request.RequestUri!.ToString());
            Assert.Equal(website, request.Headers.Referrer!.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("a\"b", body.RootElement.GetProperty("variables").GetProperty("keyword").GetString());
            return Json("""{"data":{"searchComicsAndAuthors":{"comics":[{"id":"1","title":"一"},{"id":"2","title":"二"},{"id":"3","title":"三"}]}}}""");
        });
        using var source = CreateSource(china, new HttpClient(handler));
        var result = await source.SearchAsync("a\"b", 1, 1, default);
        Assert.Equal("2", Assert.Single(result.Comics).Id);
        Assert.True(result.HasMore);
    }

    [Fact]
    public async Task ChapterOrderKeepsBooksSeparateAndUsesNumericSerials()
    {
        using var source = new KomiicSource(new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(
            """{"data":{"chaptersByComicId":[{"id":"b","serial":"1","type":"book"},{"id":"c10","serial":"10","type":"chapter"},{"id":"c2","serial":"2","type":"chapter"},{"id":"c25","serial":"2.5","type":"chapter"}]}}""")))));
        var result = await source.GetChaptersAsync("comic", default);
        Assert.Equal(new[] { "c2", "c25", "c10", "b" }, result.Select(c => c.Id));
    }

    [Theory]
    [InlineData(false, "https://komiic.com/")]
    [InlineData(true, "https://komiic.cc/")]
    public async Task PageOrderIsPreservedAndRefererIsChapterSpecific(bool china, string website)
    {
        using var source = CreateSource(china, new HttpClient(new StubHandler((request, _) =>
        {
            Assert.Equal(website + "api/query", request.RequestUri!.ToString());
            return Task.FromResult(Json(
                """{"data":{"imagesByChapterId":[{"id":"9","kid":"second-id","width":800,"height":1200},{"id":"1","kid":"first-id","width":1600,"height":1200}]}}"""));
        })));
        var result = await source.GetPagesAsync("c", "ch", default);
        Assert.Equal(new[] { "9", "1" }, result.Select(p => p.Id));
        Assert.Equal(website + "api/image/second-id", result[0].Url.ToString());
        Assert.Equal(website + "comic/c/chapter/ch", result[0].Headers!["Referer"]);
    }

    [Fact]
    public async Task GraphQlErrorsAreNotTreatedAsEmptyResults()
    {
        using var source = new KomiicSource(new HttpClient(new StubHandler((_, _) => Task.FromResult(Json(
            """{"data":null,"errors":[{"message":"quota exhausted"}]}""")))));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.GetPagesAsync("c", "ch", default));
        Assert.Contains("quota exhausted", error.Message);
    }

    [Fact]
    public void ExternalPluginLoadsWithSharedContractAndBadPluginIsReported()
    {
        using var folder = new TestFolder();
        File.Copy(typeof(KomiicSource).Assembly.Location, Path.Combine(folder.Path, "Komiic.Source.dll"));
        File.WriteAllText(Path.Combine(folder.Path, "Bad.Source.dll"), "not an assembly");
        using var bundled = new KomiicSource();
        using var bundledChina = new KomiicChinaSource();
        using var catalog = new SourceCatalog([bundledChina, bundled], folder.Path);
        Assert.Equal(2, catalog.Sources.Count);
        var original = Assert.Single(catalog.Sources, source => source.Id == "komiic");
        var china = Assert.Single(catalog.Sources, source => source.Id == "komiic-cn");
        Assert.Equal("https://komiic.com/", original.Website.ToString());
        Assert.Equal("https://komiic.cc/", china.Website.ToString());
        Assert.NotSame(bundled, original);
        Assert.NotSame(bundledChina, china);
        Assert.Single(catalog.Errors);
    }

    [Fact]
    public void BundledSourcesKeepBothRegionsSelectable()
    {
        using var folder = new TestFolder();
        using var catalog = new SourceCatalog([new KomiicChinaSource(), new KomiicSource()], folder.Path);
        Assert.Equal(new[] { "komiic-cn", "komiic" }, catalog.Sources.Select(source => source.Id));
        Assert.Equal(new[] { "Komiic（中国区）", "Komiic" }, catalog.Sources.Select(source => source.Name));
        Assert.Empty(catalog.Errors);
    }

    private static KomiicSource CreateSource(bool china, HttpClient client) =>
        china ? new KomiicChinaSource(client) : new KomiicSource(client);

    internal static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        respond(request, cancellationToken);
}

internal sealed class TestFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PAPERLEAP-tests", Guid.NewGuid().ToString("N"));
    public TestFolder() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, true);
}
