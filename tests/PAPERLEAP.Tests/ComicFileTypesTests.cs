using PAPERLEAP.Domain;

namespace PAPERLEAP.Tests;

public sealed class ComicFileTypesTests
{
    [Theory]
    [InlineData("book.PDF")]
    [InlineData("book.cbz")]
    [InlineData("book.ZIP")]
    [InlineData("book.7z")]
    [InlineData("page.jpg")]
    [InlineData("page.PNG")]
    public void SupportedBookFiles_AreRecognizedCaseInsensitively(string path) =>
        Assert.True(ComicFileTypes.IsSupportedBookFile(path));

    [Theory]
    [InlineData("book.rar")]
    [InlineData("notes.txt")]
    public void UnsupportedFiles_AreRejected(string path) =>
        Assert.False(ComicFileTypes.IsSupportedBookFile(path));
}
