using System.IO;
using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidLibraryIndexTests
{
    private readonly LibraryLocation _route = new("tree", [new("root", "漫画"), new("series", "系列")]);

    [Fact]
    public void OfflineContinuation_StopsAtMissingChaptersWithoutHidingLaterOnes()
    {
        int selected = -1;
        var order = new ReadingOrder("章", ["1", "3", "4"], 0, i => selected = i, [0, 2, 3]);
        Assert.False(order.CanContinue);
        order.Open(1);
        Assert.Equal(1, selected);
        Assert.True((order with { Position = 1 }).CanContinue);
        Assert.False((order with { Position = 2 }).CanContinue);
    }

    [Fact]
    public void Directory_SeparatesVolumesFromLoosePicturesAndIgnoresMetadata()
    {
        var index = LibraryIndex.Create([
            new("ten", "Vol10.7z", false), new("two", "Vol2.pdf", false), new("one", "Vol1.cbz", false),
            new("loose", "cover.TIFF", false), new("other", "1.webp", false), new("sub", "Vol3", true),
            new("other", "1.webp", false), new("hidden", ".Trash", true), new("mac", "__MACOSX", true),
            new("file", "info.txt", false)]);
        Assert.Equal(2, index.ImageCount);
        var books = index.Volumes(_route);
        Assert.Equal(["series", "one", "two", "sub", "ten"], books.Select(b => b.Id).ToArray());
        Assert.True(books[0].Location!.ImagesOnly);
        Assert.True(books[3].Location!.ImagesOnly);
        Assert.False(books[2].Location!.ImagesOnly);
        Assert.Equal("Vol10", books[^1].Title);
        var shelf = new Bookshelf();
        shelf.Remember(books[1]);
        var restored = Bookshelf.Load(shelf.Save()).Books.Single().Location!;
        Assert.Equal(_route.Path, restored.Path);
        Assert.Equal(_route.Root, restored.Root);
    }

    [Fact]
    public void FilterAndSort_DoNotReorderContinuousReading()
    {
        var index = LibraryIndex.Create([new("p", "p2.zip", false), new("q", "p10.zip", false), new("r", "r7.pdf", false)]);
        var items = index.Volumes(_route);
        BookEntry[] history = [items[1] with { Count = 2 }, items[0] with { Count = 0 }];
        Assert.Equal("q", LibraryIndex.Filter(items, history, "P", LibrarySort.Recent).First().Id);
        Assert.Equal("q", LibraryIndex.Filter(items, history, " p ", LibrarySort.Reverse).First().Id);
        Assert.Equal("p", LibraryIndex.Filter(items, history, "p", LibrarySort.Unread).Single().Id);
        Assert.Equal("p", items[0].Id);
    }

    [Fact]
    public void FullscreenMargin_LeavesGutterIntact()
    {
        var area = new ReaderGeometry(1000, 1000, .5f, .5f, 6, false, .1f);
        Assert.Equal(100, area.Left);
        Assert.Equal(6, area.SecondLeft - area.Left - area.FirstWidth);
        Assert.Equal(900, area.SecondLeft + area.SecondWidth);
    }
}
