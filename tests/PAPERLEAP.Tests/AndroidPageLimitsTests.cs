using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidPageLimitsTests
{
    [Fact]
    public void FolderAndArchivePages_StayGroupedInNaturalOrder()
    {
        string[][] pages =
        [
            ["第10话", "1.webp"],
            ["第2话", "10.webp"],
            ["第2话", "2.webp"]
        ];
        Array.Sort(pages, PageLimits.ComparePath);
        Assert.Equal(new[] { "第2话/2.webp", "第2话/10.webp", "第10话/1.webp" },
            pages.Select(p => string.Join("/", p)));
    }

    [Theory]
    [InlineData("封面.WebP", true)]
    [InlineData("01.JPG", true)]
    [InlineData("01.JPG.tmp", false)]
    [InlineData("book.cbz", false)]
    public void ImageFilter_RecognizesSupportedExtensions(string name, bool expected)
    {
        Assert.Equal(expected, PageLimits.IsImage(name));
    }

    [Fact]
    public void ArchivePaths_AcceptCurrentDirectoryAndSkipMetadata()
    {
        Assert.Equal(new[] { "第2话", "p01.PNG" }, PageLimits.ArchivePath(@"./第2话\p01.PNG"));
        Assert.Null(PageLimits.ArchivePath("__MACOSX/01.jpg"));
        Assert.Null(PageLimits.ArchivePath("chapter/._01.jpg"));
        Assert.Null(PageLimits.ArchivePath("../01.jpg"));
    }

    [Theory]
    [InlineData(2000, 3000)]
    [InlineData(1, 55000)]
    [InlineData(40000, 500)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void TallAndLargePages_StayWithinBitmapBudget(int width, int height)
    {
        int sample = PageLimits.SampleSize(width, height, 4096, 4096);
        Assert.True(sample > 0 && (sample & (sample - 1)) == 0);
        VerifySize((width - 1) / sample + 1, (height - 1) / sample + 1);
        var pdf = PageLimits.PdfSize(width, height, 4096, 4096);
        VerifySize(pdf.Width, pdf.Height);

        static void VerifySize(int w, int h)
        {
            Assert.InRange(w, 1, 4096);
            Assert.InRange(h, 1, 4096);
            Assert.InRange(w * h, 1, 5_000_000);
        }
    }

    [Fact]
    public void RenderSizes_RetainDetailForZoomButSubsampleCovers()
    {
        Assert.Equal((1500, 2250), PageLimits.PdfSize(600, 900, 1000, 1800));
        Assert.Equal(1, PageLimits.SampleSize(1500, 2250, 1000, 1800));
        Assert.Equal(4, PageLimits.SampleSize(1500, 2250, 200, 300));
        Assert.Throws<InvalidDataException>(() => PageLimits.SampleSize(-1, -1, 200, 300));
    }
}
