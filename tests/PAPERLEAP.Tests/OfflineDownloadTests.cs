using System.Net;
using System.Net.Http;
using System.Text;
using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class OfflineDownloadTests
{
    [Fact]
    public async Task PausedDownloadResumesMissingPagesAndOpensOfflineAfterRestart()
    {
        using var folder = new TestFolder();
        using var source = new FakeSource();
        var calls = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using (var cache = new OnlineImageCache(folder.Path, new StubHandler((request, _) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }), budgetBytes: 1))
        {
            var content = new OnlineContentStore(cache);
            await content.GetChaptersAsync(source, "book", default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => content.DownloadChapterAsync(source, "book", "chapter",
                new ImmediateProgress(value => { if (value.Saved == 1) cancellation.Cancel(); }), cancellation.Token));
            Assert.Single(calls);
            await content.DownloadChapterAsync(source, "book", "chapter", null, default);
            Assert.Equal(new[] { "/1", "/2" }, calls);
            Assert.Empty(Directory.GetFiles(folder.Path, "*.image"));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(folder.Path, "offline"), "*.image").Length);
        }
        source.Fail = true;
        using var reopened = new OnlineImageCache(folder.Path, new StubHandler((_, _) => throw new InvalidOperationException("Network used")));
        var reopenedContent = new OnlineContentStore(reopened);
        Assert.Single(await reopenedContent.GetChaptersAsync(source, "book", default));
        var pages = await reopenedContent.GetPagesAsync(source, "book", "chapter", default);
        foreach (var page in pages) Assert.Equal(new byte[] { 1, 2, 3 }, await reopened.GetAsync(source.Id, page, default));
        Assert.Equal(1, source.PageCalls);
        reopened.RemoveOffline(pages);
        Assert.All(pages, page => Assert.False(reopened.IsDownloaded(page)));
    }

    [Fact]
    public async Task IndexEncryptsHeadersAndSeparatesAccountsAndFailedRefreshPreservesSavedIndex()
    {
        using var folder = new TestFolder();
        using var source = new FakeSource();
        using var cache = new OnlineImageCache(folder.Path);
        var store = new OnlineContentStore(cache);
        var first = await store.GetPagesAsync(source, "book", "chapter", default);
        Assert.Equal("secret-account-one", first[0].Headers!["Cookie"]);
        foreach (var path in Directory.GetFiles(Path.Combine(folder.Path, "indexes")))
            Assert.DoesNotContain("secret-account-one", Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        source.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => store.GetPagesAsync(source, "book", "chapter", default, refresh: true));
        Assert.Equal(first[0].OfflineKey, (await store.GetPagesAsync(source, "book", "chapter", default))[0].OfflineKey);
        source.Fail = false;
        source.Configure(source.Settings with { Authorization = "secret-account-two" });
        var second = await store.GetPagesAsync(source, "book", "chapter", default);
        Assert.NotEqual(first[0].OfflineKey, second[0].OfflineKey);
        Assert.Equal("secret-account-two", second[0].Headers!["Cookie"]);
    }

    [Fact]
    public async Task RateLimitCoolsOnlyThatSourceAndCachedPagesRemainReadable()
    {
        using var folder = new TestFolder();
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((request, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(request.RequestUri!.AbsolutePath == "/limited" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            { Content = new ByteArrayContent([1]) };
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(3));
            return Task.FromResult(response);
        }));
        var page = new OnlinePage("1", new Uri("https://example.test/saved"), 1, 1);
        await cache.GetAsync("a", page, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("a", page with { Url = new("https://example.test/limited") }, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("a", page with { Url = new("https://example.test/new") }, default));
        await cache.GetAsync("a", page, default);
        Assert.Equal(2, calls);
        await cache.GetAsync("b", page, default);
        Assert.Equal(3, calls);
    }

    private sealed class ImmediateProgress(Action<(int Saved, int Total)> report) : IProgress<(int Saved, int Total)>
    {
        public void Report((int Saved, int Total) value) => report(value);
    }

    private sealed class FakeSource : IConfigurableComicSource
    {
        public bool Fail { get; set; }
        public int PageCalls { get; private set; }
        public string Id => "fake";
        public string Name => "fake";
        public Uri Website => new("https://example.test/");
        public SourceConnectionSettings DefaultSettings => new(Website.AbsoluteUri);
        public SourceConnectionSettings Settings { get; private set; } = new("https://example.test/", "secret-account-one");
        public string AuthorizationScheme => "Cookie";
        public void Configure(SourceConnectionSettings settings) => Settings = settings;
        public Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
            => Fail ? throw new IOException("Offline") : Task.FromResult<IReadOnlyList<OnlineChapter>>([new("chapter", "one", "chapter")]);
        public Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
        {
            if (Fail) throw new IOException("Offline");
            PageCalls++;
            return Task.FromResult<IReadOnlyList<OnlinePage>>([new("1", new("https://example.test/1"), 1, 1,
                new Dictionary<string, string> { ["Cookie"] = Settings.Authorization }), new("2", new("https://example.test/2"), 1, 1)]);
        }
        public void Dispose() { }
    }
}
