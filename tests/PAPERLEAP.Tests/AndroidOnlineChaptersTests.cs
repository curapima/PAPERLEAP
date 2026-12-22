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
}
