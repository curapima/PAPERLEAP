using System.IO;
using Paperleap.Mobile;
using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class AndroidOnlineChaptersTests
{
    private static readonly OnlineChapter[] Episodes =
    [
        new("a", "第 1 话", "chapter"), new("v1", "第 1 卷", "book"),
        new("b", "第 2 话", "chapter"), new("v2", "第 2 卷", "book")
    ];

    [Fact]
    public void DescendingDirectory_ContinuesForwardInsideSameGroup()
    {
        var chapters = new OnlineChapters(Episodes, "v1") { Descending = true };
        Assert.Equal(Episodes[3], chapters[0]);
        Assert.Equal(Episodes[1], chapters.Start);
        Assert.Equal(Episodes[3], chapters.Next(chapters.Start));
        Assert.Null(chapters.Next(Episodes[3]));

        chapters.GroupIndex = 0;
        Assert.Equal(Episodes[0], chapters.Start);
        Assert.Equal(Episodes[2], chapters.Next(chapters.Start));
        Assert.Null(chapters.Next(Episodes[2]));
    }

    [Fact]
    public void MissingProgressChapter_DoesNotResumeUnrelatedChapter()
    {
        var chapters = new OnlineChapters(Episodes, "removed");
        Assert.Null(chapters.Last);
        Assert.Equal(Episodes[0], chapters.Start);
    }

    [Fact]
    public void EmptyDirectory_ReportsMissingChapters()
    {
        Assert.Throws<InvalidDataException>(() => new OnlineChapters([], null));
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
    }

    private sealed class Source : IConfigurableComicSource
    {
        public string Id => "test";
        public string Name => "Test";
        public Uri Website => new("https://example.org/");
        public SourceConnectionSettings DefaultSettings => new(Website.AbsoluteUri);
        public SourceConnectionSettings Settings { get; private set; } = new("https://example.org/");
        public string AuthorizationScheme => "Bearer";
        public void Configure(SourceConnectionSettings settings) => Settings = settings;
        public int Directories, Pages;
        public bool Fail, Signed;
        public Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
        {
            Directories++;
            return Task.FromResult<IReadOnlyList<OnlineChapter>>(Episodes);
        }
        public Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
        {
            Pages++;
            if (Fail) throw new IOException();
            var url = new Uri(Website, chapterId + (Signed ? "?expires=123" : ""));
            return Task.FromResult<IReadOnlyList<OnlinePage>>([new("0", url, 100, 200)]);
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task ShelfResume_ReusesDirectoryAndPagesWithoutExtendingTheirLifetime()
    {
        var clock = new Clock();
        var cache = new ChapterResumeCache(clock);
        using var source = new Source();
        async Task Open(bool resume)
        {
            await cache.ChaptersAsync(source, "book", resume ? "a" : null, default);
            await cache.PagesAsync(source, source.Id, "book", "a", resume, null, default);
        }

        await Open(false);
        clock.Now += 90 * clock.TimestampFrequency;
        await Open(true);
        Assert.Equal((1, 1), (source.Directories, source.Pages));
        clock.Now += 31 * clock.TimestampFrequency;
        await Open(true);
        Assert.Equal((2, 2), (source.Directories, source.Pages));
        await Open(false);
        Assert.Equal((3, 3), (source.Directories, source.Pages));
    }

    [Fact]
    public async Task ShelfResume_IsolatesAccountsEndpointsBooksAndChapters()
    {
        var cache = new ChapterResumeCache(TimeProvider.System);
        using var source = new Source();
        async Task Open(string comic, string chapter)
        {
            await cache.ChaptersAsync(source, comic, chapter, default);
            await cache.PagesAsync(source, AccountSettings.CacheScope(source), comic, chapter, true, null, default);
        }

        await Open("book", "a");
        await Open("book", "b");
        await Open("second", "b");
        source.Configure(source.Settings with { Authorization = "token" });
        await Open("second", "b");
        source.Configure(source.Settings with { ApiBaseUrl = "https://other.example.org/" });
        await Open("second", "b");
        Assert.Equal((4, 5), (source.Directories, source.Pages));
    }

    [Fact]
    public async Task ShelfResume_RespectsPrefetchAndNeverRevivesFailedOrSignedLists()
    {
        var cache = new ChapterResumeCache(TimeProvider.System);
        using var source = new Source();
        await cache.ChaptersAsync(source, "book", null, default);
        var pending = new ChapterPrefetch(source.Id, "book", Episodes[0], false, false,
            source.GetPagesAsync, (_, _, _) => Task.CompletedTask);
        await cache.PagesAsync(source, source.Id, "book", "a", false, pending, default);
        pending.Cancel();
        Assert.Equal(1, source.Pages);
        source.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => cache.PagesAsync(source, source.Id, "book", "a", false, null, default));
        source.Fail = false;
        source.Signed = true;
        await cache.PagesAsync(source, source.Id, "book", "a", true, null, default);
        await cache.PagesAsync(source, source.Id, "book", "a", true, null, default);
        Assert.Equal(4, source.Pages);
    }

    [Fact]
    public async Task ShelfResume_EvictsOldestBookAndHonorsCancellationEvenOnHits()
    {
        var clock = new Clock();
        var cache = new ChapterResumeCache(clock);
        using var source = new Source();
        for (int i = 0; i < 5; i++)
        {
            await cache.ChaptersAsync(source, i.ToString(), "a", default);
            clock.Now++;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.ChaptersAsync(source, "4", "a", new CancellationToken(true)));
        await cache.ChaptersAsync(source, "4", "a", default);
        await cache.ChaptersAsync(source, "0", "a", default);
        Assert.Equal(6, source.Directories);
    }

    [Theory]
    [InlineData(false, false, 5, false)]
    [InlineData(false, false, 6, true)]
    [InlineData(false, true, 3, false)]
    [InlineData(false, true, 2, true)]
    [InlineData(true, false, 7, false)]
    [InlineData(true, false, 8, true)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, true, 0, true)]
    public void Prefetch_UsesDesktopBoundariesWithinSourceGroup(bool metered, bool backward, int page, bool expected)
    {
        var group = new OnlineChapters(Episodes, "v1") { Descending = true }.Group;
        var position = backward ? 1 : 0;
        var target = ChapterPrefetch.Target(group, position, page, 10, backward, metered);
        Assert.Equal(expected ? group[1 - position] : null, target);
        Assert.Null(ChapterPrefetch.Target(group, 1 - position, page, 10, backward, metered));
    }

    [Theory]
    [InlineData(false, false, "012")]
    [InlineData(false, true, "432")]
    [InlineData(true, false, "0")]
    [InlineData(true, true, "4")]
    public async Task Prefetch_ReusesExactChapterAndWarmsOnlyItsEntrance(bool metered, bool backward, string expected)
    {
        var pages = Enumerable.Range(0, 5).Select(i =>
            new OnlinePage(i.ToString(), new Uri($"https://example.org/{i}"), 100, 200)).ToArray();
        var requests = new List<(string Scope, string Page)>();
        var pending = new ChapterPrefetch("account", "book", Episodes[0], backward, metered,
            (_, _, _) => Task.FromResult<IReadOnlyList<OnlinePage>>(pages),
            (scope, page, _) =>
            {
                requests.Add((scope, page.Id));
                return Task.CompletedTask;
            });
        await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected.Select(c => ("account", c.ToString())), requests);
        Assert.True(pending.Matches("account", "book", Episodes[0]));
        Assert.False(pending.Matches("other", "book", Episodes[0]));
        Assert.False(pending.Matches("account", "other", Episodes[0]));
        Assert.False(pending.Matches("account", "book", Episodes[2]));
        Assert.Same(pages, await pending.Pages);
        pending.Cancel();
    }

    [Fact]
    public async Task LeavingChapterBoundary_CancelsInFlightImageAndSkipsFollowingPages()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var page = new OnlinePage("0", new Uri("https://example.org/page"), 100, 200);
        var pending = new ChapterPrefetch("account", "book", Episodes[0], false, false,
            (_, _, _) => Task.FromResult<IReadOnlyList<OnlinePage>>([page, page, page]),
            (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult(token);
                return Task.Delay(Timeout.Infinite, token);
            });
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pending.Cancel();
        await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ShelfResume_ReusesPreloadedPagesAndReportsFreshness()
    {
        var clock = new Clock();
        var cache = new ChapterResumeCache(clock);
        using var source = new Source();
        Assert.False(cache.HasFreshPages(source.Id, "book", "a"));

        var preloaded = source.GetPagesAsync("book", "a", default);
        await cache.ChaptersAsync(source, "book", "a", default);
        var pages = await cache.PagesAsync(source, source.Id, "book", "a", true, null, default, preloaded);

        Assert.Single(pages);
        Assert.Equal(1, source.Pages);
        Assert.True(cache.HasFreshPages(source.Id, "book", "a"));
        clock.Now += 121 * clock.TimestampFrequency;
        Assert.False(cache.HasFreshPages(source.Id, "book", "a"));
    }
}
