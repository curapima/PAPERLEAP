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
        var cover = CreateStripes(pixels);
        var original = new byte[8 * 2 * 4];
        cover.CopyPixels(original, 32, 0);
        var print = CoverVinyl.Render(cover, new ScreenSize(96, 24, 1), CancellationToken.None);
        Assert.True(print.IsFrozen);
        Assert.Equal(PixelFormats.Bgr24, print.Format);
        var colors = ReadPixels(print);
        Assert.Contains(Stripe(colors, 6), value => value < 248);
        Assert.All(Stripe(colors, 54), value => Assert.Equal(248, value));
        Assert.All(Stripe(colors, 78), value => Assert.Equal(248, value));
        var after = new byte[original.Length];
        cover.CopyPixels(after, 32, 0);
        Assert.Equal(original, after);
    }

    [Fact]
    public void Render_StrokesKeepTheLocalCoverColors()
    {
        var cover = CreateStripes([0, 0, 80, 255, 0, 40, 0, 255, 180, 0, 0, 255, 0, 0, 0, 64]);
        var print = CoverVinyl.Render(cover, new ScreenSize(96, 24, 1), CancellationToken.None);
        var pixels = ReadPixels(print);
        Assert.Contains(Stripe(pixels, 6).Chunk(3), bgr => bgr is [0, 0, 80]);
        Assert.Contains(Stripe(pixels, 30).Chunk(3), bgr => bgr is [0, 40, 0]);
        Assert.Contains(Stripe(pixels, 54).Chunk(3), bgr => bgr is [180, 0, 0]);
        // A 25% opaque black stroke remains a pale gray over the paper.
        Assert.Contains(Stripe(pixels, 78).Chunk(3), bgr => bgr is [186, 186, 186]);
    }

    [Fact]
    public void Render_GrayscaleCoversStayNeutralAtStrokeEdges()
    {
        var image = CoverVinyl.Render(CreateCover(48, 24, 42), new ScreenSize(96, 48, 1), CancellationToken.None);
        var pixels = ReadPixels(image);
        Assert.Contains(pixels, value => value is > 42 and < 248);
        for (var i = 0; i < pixels.Length; i += 3)
        {
            Assert.Equal(pixels[i], pixels[i + 1]);
            Assert.Equal(pixels[i], pixels[i + 2]);
        }
    }

    [Fact]
    public void Render_ShadowAndHighlightStrokesKeepTheOriginalGrayLevels()
    {
        var size = new ScreenSize(400, 200, 1);
        byte[] Print(byte gray) => ReadPixels(CoverVinyl.Render(CreateCover(40, 20, gray), size, CancellationToken.None));
        var shadows = Print(0);
        var midtones = Print(75);
        var highlights = Print(185);
        var pale = Print(232);
        Assert.Equal(0, shadows.Min());
        Assert.Equal(75, midtones.Min());
        Assert.Equal(185, highlights.Min());
        Assert.Equal(232, pale.Min());
        Assert.True(shadows.Count(v => v < 248) > midtones.Count(v => v < 248));
        Assert.True(highlights.Count(v => v < 248) > highlights.Length / 2);
    }

    [Fact]
    public void Render_PastelColorsSurviveWithoutSharpeningOrClipping()
    {
        var cover = CreateStripes([200, 218, 242, 255, 229, 221, 164, 255, 178, 228, 192, 255, 255, 255, 255, 255]);
        var image = CoverVinyl.Render(cover, new ScreenSize(96, 24, 1), CancellationToken.None);
        var pixels = ReadPixels(image);
        Assert.Contains(Stripe(pixels, 6).Chunk(3), bgr => bgr is [200, 218, 242]);
        Assert.Contains(Stripe(pixels, 30).Chunk(3), bgr => bgr is [229, 221, 164]);
        Assert.Contains(Stripe(pixels, 54).Chunk(3), bgr => bgr is [178, 228, 192]);
        Assert.All(Stripe(pixels, 78), value => Assert.Equal(248, value));
    }

    [Theory]
    [InlineData(44)]
    [InlineData(108)]
    public void Render_DistantStripesDoNotChangeLocalInkDensity(byte field)
    {
        var gray = AverageGray(PrintBands(field, 0), 30);
        Assert.True(gray < 248);
        Assert.Equal(gray, AverageGray(PrintBands(field, 255), 30));
    }

    [Fact]
    public void Render_GroovesCurveAroundOneOffscreenCenterAtConstantSpacing()
    {
        var image = CoverVinyl.Render(CreateCover(400, 200), new ScreenSize(400, 200, 1), CancellationToken.None);
        var pixels = ReadPixels(image);
        int Gray(int x, int y) => pixels[(y * image.PixelWidth + x) * 3];

        // Five arcs span 22 DIPs along the vertical radius through (150, 275).
        var radial = Enumerable.Range(0, image.PixelHeight).Select(y => Gray(150, y)).ToArray();
        Assert.Equal(248, radial.Max());
        Assert.True(radial.Max() - radial.Min() > 100);
        for (var y = 0; y < radial.Length - 22; y++)
            Assert.Equal(radial[y], radial[y + 22]);

        // A 3-4-5 triangle locates points on the same arc.
        for (var k = 20; k <= 55; k++)
            Assert.Equal(radial[275 - 5 * k], Gray(150 + 3 * k, 275 - 4 * k));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(2)]
    public void Render_ArcsHavePaperGapsAtEveryDpi(double dpi)
    {
        var size = ScreenSize.FromView(400, 200, dpi);
        var pixels = ReadPixels(CoverVinyl.Render(CreateCover(40, 20), size, CancellationToken.None));
        var x = (int)Math.Round(size.Width * 0.375);
        var centerY = size.Height * 1.375;
        for (var ring = 18; ring < 62; ring++)
        {
            var ridge = (int)Math.Round(centerY - ring * 4.4 * dpi);
            var groove = (int)Math.Round(centerY - (ring + 0.5) * 4.4 * dpi);
            var ink = (ridge * size.Width + x) * 3;
            var paper = (groove * size.Width + x) * 3;
            Assert.All(pixels[ink..(ink + 3)], value => Assert.Equal(0, value));
            Assert.All(pixels[paper..(paper + 3)], value => Assert.Equal(248, value));
        }
    }

    [Theory]
    [InlineData(100, 200, 400, 200)]
    [InlineData(400, 200, 100, 200)]
    [InlineData(80, 4000, 480, 135)]
    public void Render_CoverFillsWindowWithoutBlankMargins(int coverWidth, int coverHeight, int width, int height)
    {
        var size = new ScreenSize(width, height, 1);
        var image = CoverVinyl.Render(CreateCover(coverWidth, coverHeight), size, CancellationToken.None);
        Assert.Equal(width, image.PixelWidth);
        Assert.Equal(height, image.PixelHeight);
        // Only the grooves may be blank, regardless of the input aspect ratio.
        var reference = CoverVinyl.Render(CreateCover(width, height), size, CancellationToken.None);
        Assert.Equal(ReadPixels(reference), ReadPixels(image));
    }

    [Fact]
    public void Render_LeavesNearWhitePaperBlankDespiteSmallToneChanges()
    {
        var image = PrintBands(250, 247);
        Assert.Equal(248, AverageGray(image, 30));
        Assert.Equal(248, AverageGray(image, 114));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(2)]
    public void Render_AlignsGroovesAcrossDifferentCoversAndDpi(double dpi)
    {
        var size = ScreenSize.FromView(200, 200, dpi);
        var reference = CoverVinyl.Render(CreateCover(32, 32), ScreenSize.FromView(200, 200, 1), CancellationToken.None);
        var expected = ReadPixels(reference);
        var print = CoverVinyl.Render(CreateCover(80, 50), size, CancellationToken.None);
        var actual = ReadPixels(print);
        Assert.Equal((int)(200 * dpi), print.PixelWidth);
        Assert.Equal((int)(200 * dpi), print.PixelHeight);
        for (var y = 0; y < 200; y += 4)
        for (var x = 0; x < 200; x += 4)
        {
            var offset = (int)(y * dpi) * print.PixelWidth + (int)(x * dpi);
            // The one-pixel antialiasing ramp steepens with DPI around half coverage.
            // Allow for rounding the reference and the scaled image to whole bytes.
            var referenceGray = expected[(y * 200 + x) * 3];
            var scaledGray = Math.Clamp(124 + (referenceGray - 124) * dpi, 0, 248);
            Assert.InRange(Math.Abs(actual[offset * 3] - scaledGray), 0, (dpi + 1) / 2);
        }
    }

    [Fact]
    public void Render_BoundsTextureSizeAndHonorsCancellation()
    {
        var size = ScreenSize.FromView(5120, 2880, 2);
        Assert.True(size.Width * size.Height <= 3840 * 2160);
        Assert.Throws<OperationCanceledException>(() =>
            CoverVinyl.Render(CreateCover(128, 4096), size, new CancellationToken(true)));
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

    private static byte[] Stripe(byte[] pixels, int x) =>
        pixels.AsSpan((12 * 96 + x) * 3, 12 * 3).ToArray();

    private static BitmapSource CreateStripes(byte[] colors)
    {
        // Two pixels per stripe leave a solid center after bilinear sampling.
        var pixels = new byte[8 * 2 * 4];
        for (var i = 0; i < 16; i++)
            Array.Copy(colors, i % 8 / 2 * 4, pixels, i * 4, 4);
        var bitmap = BitmapSource.Create(8, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 32);
        bitmap.Freeze();
        return bitmap;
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
        return CoverVinyl.Render(bitmap, new ScreenSize(240, 144, 1), CancellationToken.None);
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
