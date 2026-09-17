using PAPERLEAP.Library;

namespace PAPERLEAP.Tests;

public sealed class ReadingHistoryTests
{
    [Fact]
    public void PersistsPagesAndLocatesMostRecentlyReadBookInFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(folder, "history.json");
        try
        {
            var first = Path.Combine(folder, "01.cbz");
            var second = Path.Combine(folder, "02.cbz");
            var store = new ReadingHistoryStore(storePath);
            store.Record(first, 12, 50);
            store.Record(second, 29, 30);
            store.Save();
            var restored = new ReadingHistoryStore(storePath);
            Assert.Equal(12, restored.Find(first.ToUpperInvariant())!.PageIndex);
            Assert.Equal(26, restored.Find(first)!.Percent);
            Assert.Equal(100, restored.Find(second)!.Percent);
            Assert.Equal(second, restored.LatestBook([first, second]));
            Assert.Equal(first, restored.LatestBook([first]));
            Assert.Equal(new[] { second, first }, restored.RecentBooks.Select(entry => entry.Path));
            Assert.Null(restored.LatestBook([Path.Combine(folder, "missing.cbz")]));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void HandlesCorruptHistoryAndClampsPages()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "invalid json");
            var store = new ReadingHistoryStore(path);
            Assert.Null(store.Find("book.cbz"));
            store.Record("book.cbz", 100, 10);
            Assert.Equal(9, store.Find("book.cbz")!.PageIndex);
            store.Record("empty.cbz", 0, 0);
            Assert.Null(store.Find("empty.cbz"));
            store.Save();
            Assert.Equal(9, new ReadingHistoryStore(path).Find("book.cbz")!.PageIndex);
        }
        finally { File.Delete(path); }
    }
}
