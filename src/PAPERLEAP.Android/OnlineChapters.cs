using System.IO;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

// Kept on the UI thread across browser instances. Only a shelf resume may
// reuse a directory and its last page list. Manual selections refresh them.
internal sealed class ChapterResumeCache(TimeProvider clock)
{
    private const int Capacity = 4;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly Dictionary<(string Scope, string Comic), Directory> _books = [];

    private sealed record Directory(long Created, IReadOnlyList<OnlineChapter> Chapters)
    {
        public string? Chapter;
        public IReadOnlyList<OnlinePage>? Pages;
    }

    public async Task<IReadOnlyList<OnlineChapter>> ChaptersAsync(IComicSource source, string comic,
        string? resumeChapter, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = AccountSettings.CacheScope(source);
        var key = (scope, comic);
        if (resumeChapter != null && _books.TryGetValue(key, out var saved) &&
            clock.GetElapsedTime(saved.Created) < Lifetime && saved.Chapters.Any(c => c.Id == resumeChapter))
            return saved.Chapters;

        _books.Remove(key);
        var chapters = await Task.Run(() => source.GetChaptersAsync(comic, token), token);
        CheckScope(source, scope, token);
        if (chapters.Count is > 0 and <= 4096)
        {
            if (_books.Count >= Capacity) _books.Remove(_books.MinBy(pair => pair.Value.Created).Key);
            _books[key] = new(clock.GetTimestamp(), chapters);
        }
        return chapters;
    }

    public bool HasFreshPages(string scope, string comic, string chapter) =>
        _books.TryGetValue((scope, comic), out var saved) &&
        clock.GetElapsedTime(saved.Created) < Lifetime &&
        saved.Chapter == chapter && saved.Pages != null;

    public async Task<IReadOnlyList<OnlinePage>> PagesAsync(IComicSource source, string scope, string comic,
        string chapter, bool resume, ChapterPrefetch? entering, CancellationToken token,
        Task<IReadOnlyList<OnlinePage>>? preloaded = null)
    {
        CheckScope(source, scope, token);
        _books.TryGetValue((scope, comic), out var saved);
        if (saved != null && clock.GetElapsedTime(saved.Created) < Lifetime)
        {
            if (resume && entering == null && saved.Chapter == chapter && saved.Pages != null) return saved.Pages;
            // A failed manual reload must not resurrect an old list on the next resume.
            if (saved.Chapter == chapter) saved.Pages = null;
        }
        else saved = null;

        var pages = await (entering?.Pages ?? preloaded ?? Task.Run(() => source.GetPagesAsync(comic, chapter, token), token));
        CheckScope(source, scope, token);
        // Signed URLs and chapter keys can expire independently of the directory.
        // Keep them in the active reader only, never persist any headers on disk.
        if (saved != null && pages.Count is > 0 and <= 512 &&
            pages.All(p => p.Url.Query.Length == 0 && p.Encryption == null))
        {
            saved.Chapter = chapter;
            saved.Pages = pages;
        }
        return pages;
    }

    private static void CheckScope(IComicSource source, string scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AccountSettings.CacheScope(source) != scope) throw new InvalidOperationException("图源设置已更改，请重新打开目录。");
    }
}

// Reversing the directory changes its presentation only. Next always follows source
// order within one group (e.g. single volumes, chapters, or a particular translation).
internal sealed class OnlineChapters
{
    public IReadOnlyList<OnlineChapter[]> Groups { get; }
    public int GroupIndex { get; set; }
    public bool Descending { get; set; }
    public OnlineChapter? Last { get; set; }
    public OnlineChapter[] Group => Groups[GroupIndex];
    public OnlineChapter Start => Last is not null && Last.Group == Group[0].Group ? Last : Group[0];
    public OnlineChapter this[int index] => Descending ? Group[^(index + 1)] : Group[index];

    public OnlineChapters(IReadOnlyList<OnlineChapter> chapters, string? lastId)
    {
        if (chapters.Count == 0) throw new InvalidDataException("这本漫画暂时没有可读章节。");
        Groups = chapters.GroupBy(c => c.Group).Select(g => g.ToArray()).ToArray();
        Last = chapters.FirstOrDefault(c => c.Id == lastId);
        if (Last is null) return;
        GroupIndex = Enumerable.Range(0, Groups.Count).First(i => Groups[i][0].Group == Last.Group);
    }

    public OnlineChapter? Next(OnlineChapter chapter)
    {
        var index = Array.IndexOf(Group, chapter);
        return index >= 0 && index + 1 < Group.Length ? Group[index + 1] : null;
    }
}

// Match the desktop reader's chapter boundary and entrance image count. Only
// one adjacent chapter may compete with the current chapter's prefetch window.
internal sealed class ChapterPrefetch
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly string _scope, _comic;
    private readonly OnlineChapter _chapter;
    public Task<IReadOnlyList<OnlinePage>> Pages { get; }
    public Task Completion { get; }

    public static OnlineChapter? Target(OnlineChapter[] group, int position, int page, int count,
        bool backward, bool metered)
    {
        var near = metered ? 1 : 3;
        if (backward ? page >= near : count - page > near + 1) return null;
        var index = position + (backward ? -1 : 1);
        return (uint)index < (uint)group.Length ? group[index] : null;
    }

    public ChapterPrefetch(string scope, string comic, OnlineChapter chapter, bool backward, bool metered,
        Func<string, string, CancellationToken, Task<IReadOnlyList<OnlinePage>>> load,
        Func<string, OnlinePage, CancellationToken, Task> fetch)
    {
        _scope = scope;
        _comic = comic;
        _chapter = chapter;
        var token = _cancel.Token;
        Pages = Task.Run(() => load(comic, chapter.Id, token), token);
        Completion = WarmAsync(backward, metered ? 1 : 3, fetch, token);
    }

    public bool Matches(string scope, string comic, OnlineChapter chapter) =>
        _scope == scope && _comic == comic && _chapter == chapter;

    private async Task WarmAsync(bool backward, int limit,
        Func<string, OnlinePage, CancellationToken, Task> fetch, CancellationToken token)
    {
        try
        {
            var pages = await Pages.ConfigureAwait(false);
            // Sequential here so the other background slots stay available for nearer pages.
            for (int i = 0; i < Math.Min(limit, pages.Count); i++)
            {
                token.ThrowIfCancellationRequested();
                await fetch(_scope, pages[backward ? pages.Count - 1 - i : i], token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* An unavailable chapter must not interrupt reading. */ }
    }

    public void Cancel()
    {
        _cancel.Cancel();
        _cancel.Dispose();
    }
}
