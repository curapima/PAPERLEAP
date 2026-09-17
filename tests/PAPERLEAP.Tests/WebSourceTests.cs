using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.Web;

namespace PAPERLEAP.Tests;

public sealed class WebSourceTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(send(request)); }
    }
    private static HttpClient Client(Func<HttpRequestMessage, string> send) => new(new Handler(r => Ok(send(r))));
    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static HttpResponseMessage Redirect(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url);
        return response;
    }

    [Fact]
    public void EightDistinctPluginsHavePublicConstructorsAndHttpsSettings()
    {
        var sources = WebSources.Create();
        try
        {
            Assert.Equal(8, sources.Count);
            Assert.Equal(8, sources.Select(s => s.Id).Distinct().Count());
            foreach (var source in sources)
            {
                Assert.NotNull(source.GetType().GetConstructor(Type.EmptyTypes));
                Assert.StartsWith("https://", ((IConfigurableComicSource)source).Settings.ApiBaseUrl);
            }
        }
        finally { foreach (var source in sources) source.Dispose(); }
    }

    [Fact]
    public async Task BaoziSearchSlicesUnpaginatedResultsAndEscapesQuery()
    {
        using var source = new BaoziSource(Client(r =>
        {
            Assert.Contains("q=a%26b", r.RequestUri!.AbsoluteUri);
            return string.Concat(Enumerable.Range(0, 6).Select(i => $"<div class='comics-card'><a class='comics-card__poster' href='/comic/{i}'></a><span class='comics-card__title'>Book {i}</span><img data-src='/cover/{i}.jpg'></div>"));
        }));
        var result = await source.SearchAsync("a&b", 2, 3, default);
        Assert.Equal(new[] { "/comic/2", "/comic/3", "/comic/4" }, result.Comics.Select(c => c.Id));
        Assert.True(result.HasMore);
        Assert.False((await source.SearchAsync("a&b", 5, 3, default)).HasMore);
    }

    [Fact]
    public async Task HtmlPaginationUsesActualSitePageSizeAcrossBatchBoundary()
    {
        using var source = new ManhuaguiSource(Client(r =>
        {
            var second = r.RequestUri!.AbsolutePath.Contains("p2");
            return "<ul id='contList'>" + string.Concat(Enumerable.Range(second ? 3 : 0, 3).Select(i =>
                $"<li><a class='bcover' href='/comic/{i}/' title='Book {i}'><img src='/cover.jpg'></a></li>")) + "</ul>" + (second ? "" : "<span class='current'>1</span><a>2</a>");
        }));
        var result = await source.SearchAsync("", 2, 3, default);
        Assert.Equal(new[] { "/comic/2/", "/comic/3/", "/comic/4/" }, result.Comics.Select(c => c.Id));
        Assert.True(result.HasMore);
    }

    [Fact]
    public async Task BaoziDirectoryDeduplicatesLatestPanelAndSortsBySiteChapterSlots()
    {
        const string link = "<div class='comics-chapters'><a href='/user/page_direct?comic_id=x&amp;section_slot=0&amp;chapter_slot={0}'>{0}</a></div>";
        using var source = new BaoziSource(Client(_ => "<div><div class='section-title'>最新章节</div>" + string.Format(link, 2) +
            "<div class='section-title'>章节目录</div>" + string.Concat(new[] { 0, 1, 2 }.Select(i => string.Format(link, i))) + "</div>"));
        var chapters = await source.GetChaptersAsync("/comic/x", default);
        Assert.Equal(new[] { "0", "1", "2" }, chapters.Select(c => c.Title));
    }

    [Fact]
    public async Task BaoziFollowsKnownReaderRedirectAndPartsWithoutLeakingApiTokenOrAppendingNextChapter()
    {
        var calls = 0;
        using var source = new BaoziSource(new HttpClient(new Handler(r =>
        {
            calls++;
            if (r.RequestUri!.Host == "www.baozimh.com") return Redirect("https://www.twmanga.com/comic/chapter/book/0_1.html");
            Assert.False(r.Headers.Contains("Authorization"));
            return r.RequestUri.AbsolutePath.EndsWith("0_1.html")
                ? Ok("<div class='comic-contain'><img data-src='https://img.test/1.jpg'><img src='https://img.test/2.jpg'></div><a href='0_1_2.html'>下一頁</a>")
                : Ok("<div class='comic-contain'><img src='https://img.test/2.jpg'><img src='https://img.test/3.jpg'></div><a href='0_2.html'>下一話</a>");
        })));
        source.Configure(source.Settings with { Authorization = "secret" });
        var pages = await source.GetPagesAsync("/comic/book", "/user/page_direct?comic_id=book", default);
        Assert.Equal(3, calls);
        Assert.Equal(new[] { "/1.jpg", "/2.jpg", "/3.jpg" }, pages.Select(p => p.Url.AbsolutePath));
        Assert.All(pages, p => Assert.False(p.Headers!.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task UnexpectedCrossHostRedirectIsRejected()
    {
        using var source = new ManhuaguiSource(new HttpClient(new Handler(_ => Redirect("https://unrelated.test/"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchAsync("", 0, 24, default));
    }

    [Fact]
    public async Task ManhuaguiDirectoryPreservesGroupsAndSignedPageOrder()
    {
        using var source = new ManhuaguiSource(Client(r => r.RequestUri!.AbsolutePath.EndsWith(".html")
            ? "SMH.imgData({\"path\":\"/book/\",\"files\":[\"2.jpg\",\"1.jpg\"],\"sl\":{\"e\":123,\"m\":\"a+b\"}});"
            : "<h4>单行本</h4><div id='chapter-list-1'><ul><li><a class='status0' href='/comic/a/2.html' title='卷2'></a></li><li><a class='status0' href='/comic/a/1.html' title='卷1'></a></li></ul></div>"));
        var chapters = await source.GetChaptersAsync("/comic/a/", default);
        Assert.Equal(new[] { "卷1", "卷2" }, chapters.Select(c => c.Title));
        Assert.All(chapters, c => Assert.Equal("单行本", c.Group));
        var pages = await source.GetPagesAsync("/comic/a/", chapters[0].Id, default);
        Assert.Equal("/book/2.jpg", pages[0].Url.AbsolutePath);
        Assert.Contains("m=a%2Bb", pages[0].Url.Query);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dm5FamilyResolvesMultiImageBatchesAndSingleQuotedSigningSuffix(bool bz)
    {
        var imageCalls = 0;
        var prefix = bz ? "MANGABZ" : "DM5";
        var client = Client(r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith(".ashx"))
                return $"var {prefix}_IMAGE_COUNT=3;var {prefix}_CID=42;var DM5_MID=1;var DM5_VIEWSIGN_DT='date';var DM5_VIEWSIGN='sign';";
            imageCalls++;
            Assert.Equal("https://" + (bz ? "mangabz.com" : "www.dm5.com") + "/m42/", r.Headers.Referrer!.AbsoluteUri);
            return r.RequestUri.Query.Contains("page=1")
                ? "var pix='https://cdn.test';var pvalue=['/1.jpg','/2.jpg'];pvalue[i]=pix+pvalue[i]+'?key=a';"
                : "var pix='https://cdn.test';var pvalue=['/3.jpg'];pvalue[i]=pix+pvalue[i]+'?key=a';";
        });
        using Dm5Source source = bz ? new MangaBzSource(client) : new Dm5Source(client);
        var pages = await source.GetPagesAsync("/book/", "/m42/", default);
        Assert.Equal(2, imageCalls);
        Assert.Equal(3, pages.Count);
        Assert.All(pages, p => Assert.Equal("?key=a", p.Url.Query));
    }

    [Fact]
    public async Task Dm5HonorsAscendingDirectoryAndLockedLabels()
    {
        using var source = new Dm5Source(Client(_ => "<div class='detail-list-title'><a class='order'>正序</a><a class='block'>连载（2）</a></div>" +
            "<div id='chapterlistload'><ul><li><a href='/m1/'><p class='title'>第一话</p></a></li><li><a href='/m2/'><p class='title'>第二话</p><i class='detail-lock'></i></a></li></ul></div>"));
        var chapters = await source.GetChaptersAsync("/book/", default);
        Assert.Equal("/m1/", chapters[0].Id);
        Assert.StartsWith("🔒", chapters[1].Title);
        Assert.Equal("连载", chapters[0].Group);
    }

    [Fact]
    public async Task ManhuaduiSupportsAbsoluteAndConfiguredRelativeImages()
    {
        using var source = new ManhuaduiSource(Client(r => r.RequestUri!.AbsolutePath.EndsWith("config.js")
            ? "resHost:{domain:[\"https://images.test\"]}" : "var chapterImages = [\"one.jpg\",\"/two.jpg\"];var chapterPath='book/';"));
        var pages = await source.GetPagesAsync("/book/", "/chapter/", default);
        Assert.Equal(new[] { "https://images.test/book/one.jpg", "https://images.test/two.jpg" }, pages.Select(p => p.Url.AbsoluteUri));
    }

    [Fact]
    public async Task ManhuarenWebRetainsGroupsAndReadsEmbeddedImagesWithoutCreatingAccounts()
    {
        using var source = new ManhuarenSource(Client(r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            if (r.RequestUri!.AbsolutePath.Contains("list-p"))
                return "<ul class='manga-list-2'><li><p class='manga-list-2-title'><a href='/book/?from=list'>Book</a></p></li></ul>";
            if (r.RequestUri.AbsolutePath == "/book/")
                return "<ul class='detail-list-select' id='detail-list-select-1'><li><a class='chapteritem' href='/m2/'>2</a></li><li><a class='chapteritem' href='/m1/'>1</a></li></ul><ul class='detail-list-select' id='detail-list-select-2'><li><a class='chapteritem' href='/m3/'>卷1</a></li></ul>";
            return "var newImgs=['https://img.test/2.jpg?key=signed','https://img.test/1.jpg?key=signed'];";
        }));
        Assert.Equal("/book/", Assert.Single((await source.SearchAsync("", 0, 2, default)).Comics).Id);
        var chapters = await source.GetChaptersAsync("/book/", default);
        Assert.Equal(new[] { "/m1/", "/m2/", "/m3/" }, chapters.Select(c => c.Id));
        Assert.Equal("单行本", chapters[2].Group);
        var pages = await source.GetPagesAsync("/book/", "/m1/", default);
        Assert.Equal("https://img.test/2.jpg?key=signed", pages[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task SourceErrorsAreVisibleInsteadOfEmptyBookshelves()
    {
        using var source = new ManhuarenSource(Client(_ => "<html>App download only</html>"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchAsync("", 0, 2, default));
        Assert.Contains("结构已变化", error.Message);
        using var guarded = new ManhuaduiSource(Client(_ => "<html><title>Just a moment...</title></html>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => guarded.SearchAsync("", 0, 2, default));
    }

    [Fact]
    public async Task MangaDexFetchesAllDirectoryPagesAndCreditsGroups()
    {
        var calls = 0;
        using var source = new MangaDexSource(Client(r =>
        {
            calls++;
            var second = r.RequestUri!.Query.Contains("offset=500");
            var count = second ? 1 : 500;
            return JsonSerializer.Serialize(new { total = 501, data = Enumerable.Range(second ? 500 : 0, count).Select(i => new
            {
                id = "c" + i, attributes = new { pages = i == 1 ? 0 : 3, chapter = i.ToString(), title = "Title", translatedLanguage = "zh", externalUrl = (string?)null },
                relationships = new[] { new { type = "scanlation_group", attributes = new { name = "Group A" } } }
            }) });
        }));
        var chapters = await source.GetChaptersAsync("a", default);
        Assert.Equal(2, calls);
        Assert.Equal(500, chapters.Count);
        Assert.Equal("c500", chapters[^1].Id);
        Assert.All(chapters, c => Assert.Equal("zh · Group A", c.Group));
    }

    [Fact]
    public async Task MangaDexSearchAndImageServerKeepResponseOrder()
    {
        using var source = new MangaDexSource(Client(r => r.RequestUri!.AbsolutePath.Contains("at-home")
            ? """{"baseUrl":"https://node.test","chapter":{"hash":"hash","data":["2.png","1.png"]}}"""
            : """{"total":1,"data":[{"id":"book","attributes":{"title":{"en":"English","zh":"中文"}},"relationships":[{"type":"cover_art","attributes":{"fileName":"cover.jpg"}}]}]}"""));
        var result = await source.SearchAsync("a&b", 0, 2, default);
        Assert.Equal("中文", Assert.Single(result.Comics).Title);
        Assert.False(result.HasMore);
        var pages = await source.GetPagesAsync("book", "ch", default);
        Assert.Equal("https://node.test/data/hash/2.png", pages[0].Url.AbsoluteUri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CccUsesSessionKeyAndDecodesImageBeforeCacheAndOfflineStorage(bool account)
    {
        var credential = account ? "my-session" : "freeforccc2020reading";
        var apiKey = SHA512.HashData(Encoding.UTF8.GetBytes(credential))[..32];
        var imageKey = RandomNumberGenerator.GetBytes(32);
        var imageIv = RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = apiKey;
        var encryptedKey = Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(Convert.ToHexString(imageKey) + ":" + Convert.ToHexString(imageIv)), apiKey[15..31]));
        using var source = new CreativeComicSource(Client(r =>
        {
            Assert.Equal("web_desktop", r.Headers.GetValues("device").Single());
            Assert.Equal(account, r.Headers.Contains("Authorization"));
            return r.RequestUri!.AbsolutePath.Contains("/image/")
                ? JsonSerializer.Serialize(new { code = 0, data = new { key = encryptedKey } })
                : """{"code":0,"data":{"chapter":{"proportion":[{"id":1}]}}}""";
        }));
        if (account) source.Configure(source.Settings with { Authorization = credential });
        var page = Assert.Single(await source.GetPagesAsync("book", "chapter", default)) with { OfflineKey = new string('A', 64) };
        aes.Key = imageKey;
        byte[] expected = [137, 80, 78, 71, 1, 2, 3];
        var encryptedImage = aes.EncryptCbc(Encoding.UTF8.GetBytes("data:image/png;base64," + Convert.ToBase64String(expected)), imageIv);
        var directory = Path.Combine(Path.GetTempPath(), "paperleap-ccc-" + Guid.NewGuid());
        try
        {
            using (var cache = new OnlineImageCache(directory, new Handler(r =>
            {
                Assert.False(r.Headers.Contains("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(encryptedImage) };
            })))
            {
                Assert.Equal(expected, await cache.GetAsync(source.Id, page, default));
                await cache.SaveOfflineAsync(source.Id, page, default);
            }
            using var offline = new OnlineImageCache(directory, new Handler(_ => throw new Exception("Unexpected network")));
            Assert.Equal(expected, await offline.GetAsync(source.Id, page, default));
            var roundtrip = JsonSerializer.Deserialize<OnlinePage>(JsonSerializer.Serialize(page));
            Assert.Equal(page.Encryption, roundtrip!.Encryption);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ScriptDecoderHandlesPackingUnicodeAndNeverExecutesCode()
    {
        Assert.Equal("var files=['one.jpg'];", ScriptData.Unpack("""eval(function(p,a,c,k,e,d){return p;}('0 1=[\'2.3\'];',4,4,'var|files|one|jpg'.split('|'),0,{}))"""));
        Assert.Equal("你好/", ScriptData.StringValue("'\\u4f60\\u597d\\/'"));
        const string code = "while(true){};fetch('https://example.test')";
        Assert.Equal(code, ScriptData.Unpack(code));
        Assert.Throws<InvalidDataException>(() => ScriptData.DecompressBase64("%%%"));
    }

    [Fact]
    public async Task CancelledRequestsDoNotRunNetwork()
    {
        using var source = new MangaBzSource(Client(_ => throw new Exception("Unexpected network")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.SearchAsync("", 0, 24, new CancellationToken(true)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => source.SearchAsync("", -1, 24, default));
    }
}
