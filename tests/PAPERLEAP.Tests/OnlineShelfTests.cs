using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class OnlineShelfTests
{
    private static OnlineReadingProgress Progress(string chapter = "ch2", int page = 8) =>
        new(chapter, "第 02 话", "chapter", page, 24, DateTimeOffset.UtcNow);

    [Fact]
    public async Task ReadingWithoutFavoritePersistsAndCanBeFavoritedLater()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "shelf.json");
        var shelf = new OnlineShelfStore(path);
        await shelf.RecordReadingAsync("a", "A", "https://example.test", new("1", "漫画"), Progress(page: 4));
        var reopened = new OnlineShelfStore(path);
        Assert.Empty(reopened.Books);
        Assert.Equal(4, Assert.Single(reopened.RecentBooks).Progress!.PageIndex);
        await reopened.SaveProgressAsync("a", "1", Progress(page: 9));
        await reopened.AddAsync("a", "A", "https://example.test", new("1", "漫画"));
        Assert.Equal(9, Assert.Single(reopened.Books).Progress!.PageIndex);
        Assert.Single(reopened.RecentBooks);
    }

    [Fact]
    public async Task ReadingDoesNotRestoreRemovedFavoriteOrOverwriteNewerProgress()
    {
        using var folder = new TestFolder();
        var shelf = new OnlineShelfStore(Path.Combine(folder.Path, "shelf.json"));
        await shelf.AddAsync("a", "A", "https://example.test", new("1", "漫画"));
        await shelf.SetOnShelfAsync("a", "1", false);
        var newest = Progress(page: 12);
        await shelf.RecordReadingAsync("a", "A", "https://example.test", new("1", "漫画"), newest);
        await shelf.RecordReadingAsync("a", "A", "https://example.test", new("1", "漫画"),
            newest with { PageIndex = 2, ReadAt = newest.ReadAt.AddMinutes(-1) });
        Assert.Empty(shelf.Books);
        Assert.Equal(12, Assert.Single(shelf.RecentBooks).Progress!.PageIndex);
    }

    [Fact]
    public async Task RecentReadingKeepsSourcesSeparateAndClampsPageNumbers()
    {
        using var folder = new TestFolder();
        var shelf = new OnlineShelfStore(Path.Combine(folder.Path, "shelf.json"));
        var first = Progress(page: 100);
        await shelf.RecordReadingAsync("a", "A", "https://example.test", new("1", "同名"), first);
        await shelf.RecordReadingAsync("b", "B", "https://example.test", new("1", "同名"),
            first with { ReadAt = first.ReadAt.AddMinutes(1), PageIndex = -5 });
        Assert.Equal(new[] { "b", "a" }, shelf.RecentBooks.Select(entry => entry.SourceId));
        Assert.Equal(0, shelf.RecentBooks[0].Progress!.PageIndex);
        Assert.Equal(23, shelf.RecentBooks[1].Progress!.PageIndex);
    }

    [Fact]
    public async Task AddUsesSourceAndComicIdentityAndKeepsProgressOnReadd()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "shelf.json");
        var shelf = new OnlineShelfStore(path);
        await shelf.AddAsync("a", "来源 A", "https://example.test", new("1", "同名漫画"));
        await shelf.SaveProgressAsync("a", "1", Progress());
        await shelf.AddAsync("a", "改名后的来源", "https://example.test", new("1", "改名后的漫画"));
        await shelf.AddAsync("b", "来源 B", "https://example.test", new("1", "同名漫画"));
        var reopened = new OnlineShelfStore(path);
        Assert.Equal(2, reopened.Books.Count);
        Assert.Equal(8, reopened.Find("a", "1")!.Progress!.PageIndex);
        Assert.Equal("改名后的漫画", reopened.Find("a", "1")!.Comic.Title);
        Assert.Null(reopened.Find("b", "1")!.Progress);
    }

    [Fact]
    public async Task RemovalIsReversibleAndProgressDoesNotReaddBook()
    {
        using var folder = new TestFolder();
        var shelf = new OnlineShelfStore(Path.Combine(folder.Path, "shelf.json"));
        await shelf.AddAsync("a", "A", "https://example.test", new("1", "漫画"));
        await shelf.SetOnShelfAsync("a", "1", false);
        await shelf.SaveProgressAsync("a", "1", Progress());
        Assert.Empty(shelf.Books);
        await shelf.SetOnShelfAsync("a", "1", true);
        Assert.Equal(8, Assert.Single(shelf.Books).Progress!.PageIndex);
        await shelf.SaveProgressAsync("a", "uncollected", Progress());
        Assert.Null(shelf.Find("a", "uncollected"));
    }

    [Fact]
    public async Task OverlappingWritesKeepBothBooksAndIgnoreOlderProgress()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "shelf.json");
        var shelf = new OnlineShelfStore(path);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => shelf.AddAsync("a", "A", "https://example.test", new(i.ToString(), "漫画"))));
        var newest = Progress(page: 12);
        await shelf.SaveProgressAsync("a", "0", newest);
        await shelf.SaveProgressAsync("a", "0", newest with { PageIndex = 1, ReadAt = newest.ReadAt.AddSeconds(-1) });
        var reopened = new OnlineShelfStore(path);
        Assert.Equal(12, reopened.Books.Count);
        Assert.Equal(12, reopened.Find("a", "0")!.Progress!.PageIndex);
    }

    [Fact]
    public async Task BadPrimaryRecoversBackupAndBadBothFilesRemainUntouched()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "shelf.json");
        var shelf = new OnlineShelfStore(path);
        await shelf.AddAsync("a", "A", "https://example.test", new("1", "漫画"));
        await shelf.SaveProgressAsync("a", "1", Progress());
        File.WriteAllText(path, "broken primary");
        var recovered = new OnlineShelfStore(path);
        Assert.Single(recovered.Books);
        Assert.NotNull(recovered.LoadWarning);
        File.WriteAllText(path + ".bak", "broken backup");
        var unreadable = new OnlineShelfStore(path);
        await Assert.ThrowsAsync<IOException>(() => unreadable.AddAsync("a", "A", "https://example.test", new("2", "另一本")));
        Assert.Equal("broken primary", File.ReadAllText(path));
        Assert.Equal("broken backup", File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public async Task FailedWriteDoesNotPretendBookWasSaved()
    {
        using var folder = new TestFolder();
        var blocker = Path.Combine(folder.Path, "not-a-directory");
        File.WriteAllText(blocker, "blocked");
        var shelf = new OnlineShelfStore(Path.Combine(blocker, "shelf.json"));
        await Assert.ThrowsAnyAsync<IOException>(() => shelf.AddAsync("a", "A", "https://example.test", new("1", "漫画")));
        Assert.Empty(shelf.Books);
    }

    [Fact]
    public void ResumeUsesStableChapterIdentityAndNeverCrossesGroups()
    {
        OnlineChapter[] chapters = [new("ch-new", "新增章节", "chapter"), new("ch2", "第二话", "chapter"), new("book1", "第一卷", "book")];
        var result = ShelfResume.Resolve(chapters, Progress());
        Assert.Equal(1, result.Index);
        Assert.Equal(8, result.PageIndex);
        Assert.Equal(2, result.Chapters.Count);
        Assert.Throws<InvalidDataException>(() => ShelfResume.Resolve(chapters, Progress("deleted")));
        Assert.Throws<InvalidDataException>(() => ShelfResume.Resolve(chapters, Progress() with { Group = "book" }));
        Assert.Throws<InvalidDataException>(() => ShelfResume.Resolve([], null));
    }

    [Fact]
    public async Task SavedCoverIsIndependentOfTemporaryImageCacheAndSurvivesRestart()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "shelf.json");
        var shelf = new OnlineShelfStore(path);
        await shelf.SaveCoverAsync("a/../b", "1/2", [1, 2, 3]);
        var reopened = new OnlineShelfStore(path);
        var coverPath = reopened.CoverPath("a/../b", "1/2");
        Assert.StartsWith(Path.Combine(folder.Path, "shelf-covers") + Path.DirectorySeparatorChar, coverPath);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(coverPath));
    }
}
