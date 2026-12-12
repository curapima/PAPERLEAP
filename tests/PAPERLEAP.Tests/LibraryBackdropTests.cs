using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PAPERLEAP.Controls;

namespace PAPERLEAP.Tests;

public sealed class LibraryBackdropTests
{
    [Fact]
    public void Render_PreservesSourceAndPrintsTransparencyAsBlankPaper()
    {
        byte[] pixels = [0, 0, 0, 255, 0, 0, 255, 255, 0, 0, 0, 0, 255, 255, 255, 255];
        var cover = BitmapSource.Create(4, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
        cover.Freeze();
        var print = CoverHalftone.Render(cover, new ScreenSize(96, 24, 3), CancellationToken.None);
        Assert.True(print.IsFrozen);
        Assert.Equal(PixelFormats.Bgr24, print.Format);
        var colors = ReadPixels(print);
        double Mean(int start) => colors.Skip((12 * 96 + start) * 3).Take(12 * 3).Average(b => (int)b);
        Assert.True(Mean(6) < Mean(30));
        Assert.True(Mean(30) < Mean(54));
        Assert.Equal(248, Mean(54));
        Assert.Equal(Mean(54), Mean(78));
        var original = new byte[16];
        cover.CopyPixels(original, 16, 0);
        Assert.Equal(pixels, original);
    }

    [Fact]
    public void Render_KeepsRedGreenAndBlueInTheirOriginalRegions()
    {
        byte[] pixels = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 0, 0, 255, 128];
        var cover = BitmapSource.Create(4, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
        cover.Freeze();
        var print = CoverHalftone.Render(cover, new ScreenSize(96, 24, 3), CancellationToken.None);
        var bgr = ReadPixels(print);
        double Channel(int x, int channel) => Enumerable.Range(0, 12)
            .Average(dx => (int)bgr[(12 * 96 + x + dx) * 3 + channel]);

        // Bgr24 stores the red channel last.
        foreach (var (x, primary) in new[] { (6, 2), (30, 1), (54, 0) })
        {
            Assert.Equal(248, Channel(x, primary));
            for (var channel = 0; channel < 3; channel++)
            {
                if (channel != primary) Assert.True(Channel(x, channel) < 200);
            }
        }
        Assert.Equal(248, Channel(78, 2));
        Assert.InRange(Channel(78, 0), Channel(6, 0) + 1, 247);
        Assert.Equal(Channel(78, 0), Channel(78, 1));
    }

    [Theory]
    [InlineData(44, 160)]
    [InlineData(206, 234)]
    public void Render_PreservesOriginalFineDotDensity(byte field, int expectedGray)
    {
        // A distant black or white stripe should not change the field's ink density.
        foreach (byte stroke in new byte[] { 0, 255 })
        {
            var image = PrintBands(field, stroke);
            Assert.InRange(AverageGray(image, 30), expectedGray - 0.5, expectedGray + 0.5);
        }
    }

    [Fact]
    public void Render_LeavesNearWhitePaperBlankDespiteSmallToneChanges()
    {
        var image = PrintBands(250, 247);
        Assert.Equal(248, AverageGray(image, 30));
        Assert.Equal(248, AverageGray(image, 114));
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(1.25, 4)]
    [InlineData(2, 6)]
    public void Render_AlignsStaggeredDotsAcrossDifferentCovers(double dpi, int step)
    {
        var size = ScreenSize.FromView(120, 80, dpi);
        Assert.Equal(step, size.Step);
        foreach (var source in new[] { CreateCover(32, 4096), CreateCover(80, 50, 120) })
        {
            var print = CoverHalftone.Render(source, size, CancellationToken.None);
            var gray = ReadPixels(print);
            Assert.Equal(size.Width, print.PixelWidth);
            Assert.Equal(size.Height, print.PixelHeight);
            Assert.True(gray[0] < gray[3 * step]);
            Assert.Equal(gray[0], gray[3 * 2 * step]);
            Assert.Equal(gray[0], gray[3 * (step * size.Width + step)]);
        }
    }

    [Fact]
    public void Render_BoundsTextureSizeAndHonorsCancellation()
    {
        var size = ScreenSize.FromView(5120, 2880, 2);
        Assert.True(size.Width * size.Height <= 3840 * 2160);
        Assert.Throws<OperationCanceledException>(() =>
            CoverHalftone.Render(CreateCover(128, 4096), size, new CancellationToken(true)));
    }

    [Fact]
    public Task BeginView_RetainsPreviousPrintAndReusesSameCover() =>
        WpfAppTestHost.RunAsync(async () =>
        {
            var backdrop = CreateBackdrop();
            var cover = CreateCover(100, 200);
            await backdrop.ShowAsync(cover);
            var brush = Assert.IsType<ImageBrush>(backdrop.Current.Background);
            backdrop.BeginView();
            Assert.Same(brush, backdrop.Current.Background);
            await backdrop.ShowAsync(cover);
            Assert.Same(brush, backdrop.Current.Background);
            await backdrop.ShowAsync(CreateCover(120, 160));
            Assert.NotSame(brush, backdrop.Current.Background);
            backdrop.Clear();
        });

    [Fact]
    public Task RapidRequests_OnlyPublishLastCoverAndDiscardPendingWorkOnClear() =>
        WpfAppTestHost.RunAsync(async () =>
        {
            var backdrop = CreateBackdrop();
            var first = backdrop.ShowAsync(CreateCover(100, 150));
            var last = backdrop.ShowAsync(CreateCover(140, 200, 255));
            await Task.WhenAll(first, last);
            var brush = Assert.IsType<ImageBrush>(backdrop.Current.Background);
            var image = Assert.IsAssignableFrom<BitmapSource>(brush.ImageSource);
            Assert.True(ReadPixels(image).All(p => p == 248));
            var pending = backdrop.ShowAsync(CreateCover(360, 540));
            backdrop.Clear();
            await pending;
            Assert.Null(backdrop.Previous.Background);
            Assert.Null(backdrop.Current.Background);
        });

    private static LibraryBackdrop CreateBackdrop()
    {
        var backdrop = new LibraryBackdrop();
        backdrop.Measure(new Size(320, 200));
        backdrop.Arrange(new Rect(0, 0, 320, 200));
        backdrop.UpdateLayout();
        return backdrop;
    }

    private static byte[] ReadPixels(BitmapSource image)
    {
        var stride = image.PixelWidth * 3;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static BitmapSource PrintBands(byte field, byte stroke)
    {
        const int width = 40;
        const int height = 24;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            byte value = i % width is 19 or 20 ? stroke : field;
            pixels[4 * i] = pixels[4 * i + 1] = pixels[4 * i + 2] = value;
            pixels[4 * i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, 4 * width);
        bitmap.Freeze();
        return CoverHalftone.Render(bitmap, new ScreenSize(240, 144, 3), CancellationToken.None);
    }

    private static double AverageGray(BitmapSource image, int x)
    {
        var pixels = new byte[12 * 12 * 3];
        image.CopyPixels(new Int32Rect(x, 60, 12, 12), pixels, 12 * 3, 0);
        return pixels.Average(value => (int)value);
    }

    private static BitmapSource CreateCover(int width, int height, byte tone = 0)
    {
        var pixels = new byte[width * height];
        Array.Fill(pixels, tone);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
        bitmap.Freeze();
        return bitmap;
    }
}
