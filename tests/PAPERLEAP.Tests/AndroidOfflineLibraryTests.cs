using System.IO;
using Paperleap.Mobile;
using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class AndroidOfflineLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "paperleap-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly OfflineChapter Chapter = new("scope", "site", "../book", "漫画",
        new OnlineChapter("../1", "第 1 章", "main"), 0, []);

    private static OnlinePage[] Pages(string secret) => Enumerable.Range(1, 3).Select(i =>
        new OnlinePage(i.ToString(), new Uri($"https://example.invalid/{i}?sig={secret}"), 1, 2,
            new Dictionary<string, string> { ["Authorization"] = secret })).ToArray();

    [Fact]
    public async Task PauseAndRestart_ReusesOnlyCompletePagesWithNoSavedCredentials()
    {
        var first = new OfflineLibrary(_root);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.DownloadAsync(Chapter, Pages("PrivateAccessToken"),
            (_, _) => Task.FromResult<byte[]>([42, 7]), p => { if (p.Saved == 1) cancel.Cancel(); }, cancel.Token));
        var manifest = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        var json = await File.ReadAllTextAsync(manifest);
        Assert.DoesNotContain("PrivateAccessToken", json);
        Assert.DoesNotContain("example.invalid", json);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));

        var second = new OfflineLibrary(_root);
        second.Load();
        var incomplete = second.Snapshot().Single();
        Assert.False(incomplete.Complete);
        Assert.Equal(1, incomplete.Saved);
        List<string> fetched = [];
        await second.DownloadAsync(Chapter, Pages("RefreshedToken"), (p, _) =>
        {
            fetched.Add(p.Id);
            return Task.FromResult<byte[]>([12]);
        }, _ => { }, default);
        Assert.Equal(["2", "3"], fetched.ToArray());
        var current = second.Find(Chapter.Key)!;
        Assert.True(current.Complete);
        Assert.Equal(4, current.Bytes);
        Assert.Equal(new byte[] { 42, 7 }, await second.ReadAsync(current.Info, 0, default));
        Assert.Null(second.Find(OfflineChapter.KeyFor("other", Chapter.Comic, Chapter.Chapter.Id)));
        second.Remove(current.Info);
        Assert.Empty(second.Snapshot());
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task ReorderedOrMissingPage_IsFetchedAgainWithoutMixingChapters()
    {
        var library = new OfflineLibrary(_root);
        var pages = Pages("one");
        await library.DownloadAsync(Chapter, pages, (_, _) => Task.FromResult<byte[]>([1]), _ => { }, default);
        var done = library.Snapshot().Single();
        library.Invalidate(done.Info, 1);
        Assert.Equal(2, library.Snapshot().Single().Saved);
        pages[0] = pages[0] with { Id = "new" };
        var calls = 0;
        await library.DownloadAsync(Chapter, pages, (_, _) =>
        {
            calls++;
            return Task.FromResult<byte[]>([2]);
        }, _ => { }, default);
        Assert.Equal(2, calls);
        Assert.Equal(3, Directory.GetFiles(_root, "*.image", SearchOption.AllDirectories).Length);
        Assert.True(library.Snapshot().Single().Complete);
    }

    [Fact]
    public async Task InvalidTransfer_CannotBeMarkedComplete()
    {
        var library = new OfflineLibrary(_root);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.DownloadAsync(Chapter,
            Pages("sig"), (_, _) => Task.FromResult(Array.Empty<byte>()), _ => { }, default));
        Assert.False(library.Snapshot().Single().Complete);
        Assert.Empty(Directory.GetFiles(_root, "*.image", SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
