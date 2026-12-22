using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public class AndroidBookshelfTests
{
    [Fact]
    public void ReadingAnotherChapter_UpdatesOneShelfEntryAndPreservesOtherProgress()
    {
        var shelf = new Bookshelf();
        var comic = new BookEntry("s:1", "漫画", "s", "1", "2", "第二话", Page: 7, Count: 10);
        var local = new BookEntry("content://file/1", "本地", Count: 5, Page: 3);
        shelf.Remember(comic);
        shelf.Remember(local);
        var next = comic with { ChapterId = "3", ChapterTitle = "第三话", Page = 0 };
        shelf.Remember(next);

        var restored = Bookshelf.Load(shelf.Save());
        Assert.Equal(new[] { next, local }, restored.Books);
        restored.Remove(comic.Id);
        Assert.Equal(local, Assert.Single(restored.Books));
    }

    [Fact]
    public void AShorterReplacementFile_ResumesWithinBounds()
    {
        var book = new BookEntry("file", "书", Page: 19, Count: 20);
        Assert.Equal(6, book.ResumeIndex(7));
        Assert.Equal(0, book.ResumeIndex(0));
        Assert.Empty(Bookshelf.Load("{").Books);
    }
}
