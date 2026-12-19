using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;

namespace PAPERLEAP.Tests;

public sealed class ComicHdTests
{
    [Fact]
    public void ColorCorrections_PreserveChannelDifferencesAndTransparentPixels()
    {
        byte[] pixels = [40, 80, 212, 255, 4, 18, 200, 255, 150, 220, 255, 255, 22, 68, 90, 112];
        var page = new RenderedPage(4, 1, 16, pixels);
        var gray = ComicPageProcessor.ReadLuma(page, false, default, out var color);
        Assert.True(color);
        Assert.NotNull(gray);
        Assert.Equal(4, gray.Length);
        ComicPageProcessor.ApplyLuma(pixels, [180, 70, 160, 180], true, default);
        Assert.Equal(new byte[] { 72, 112, 244, 255, 1, 15, 197, 255, 150, 220, 255, 255, 22, 68, 90, 112 }, pixels);
    }

    [Fact]
    public void SmallColorMark_DoesNotDisableDenoisingOrDiscardColor()
    {
        var pixels = new byte[16 * 16 * 4];
        Array.Fill(pixels, (byte)255);
        pixels[4] = 0;
        var page = new RenderedPage(16, 16, 64, pixels);
        var gray = ComicPageProcessor.ReadLuma(page, true, default, out var color);
        Assert.True(color);
        Assert.NotNull(gray);
        Assert.Equal(255, gray[0]);
        Assert.True(gray[1] < 255);
    }

    [Fact]
    public void SoftColorStroke_GainsContrastWithoutChangingFlatFillsOrSource()
    {
        const int width = 413, height = 64;
        var pixels = new byte[width * height * 4];
        byte[] edge = [25, 28, 43, 87, 159, 203, 218, 221];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var p = (y * width + x) * 4;
                var value = edge[Math.Clamp(x - 380, 0, edge.Length - 1)];
                pixels[p] = (byte)(value - 20);
                pixels[p + 1] = value;
                pixels[p + 2] = (byte)(value + 15);
                pixels[p + 3] = (byte)(x == 0 ? 0 : 255);
            }
        }

        var before = pixels.ToArray();
        var page = new RenderedPage(width, height, width * 4, pixels);
        var request = RenderRequest.FullPage(0, width) with { Flags = RenderFlags.ComicHd };
        var result = ComicPageProcessor.Apply(page, request, default);
        var row = width * 30 * 4;
        var middle = row + 384 * 4 + 1;
        var output = result.Pixels;
        Assert.Equal(before, pixels);
        Assert.Equal(before[row..(row + 100)], output[row..(row + 100)]);
        Assert.Equal(before[^100..], output[^100..]);
        Assert.True(output[middle] - output[middle - 4] > before[middle] - before[middle - 4]);
        Assert.Equal(20, output[middle] - output[middle - 1]);
        Assert.Equal(15, output[middle + 1] - output[middle]);
    }

    [Fact]
    public void OversizedOutputsAndCanceledPages_AvoidPixelReadback()
    {
        var page = RenderedPage.FromNative(800, 1000, 3200, new object(), () => throw new InvalidOperationException());
        var request = RenderRequest.FullPage(0, 4096) with { Flags = RenderFlags.ComicHd };
        Assert.Same(page, ComicPageProcessor.Apply(page, request, default));
        Assert.Throws<OperationCanceledException>(() => ComicPageProcessor.Apply(page, request, new CancellationToken(true)));
    }

    [Fact]
    public void HdModelIsEmbeddedAndExistingQualitySelectionIsPreserved()
    {
        using var model = typeof(ComicPageProcessor).Assembly.GetManifestResourceStream("comic-hd.onnx");
        Assert.NotNull(model);
        Assert.True(model.Length > 0);
        using var folder = new TestFolder();
        var path = System.IO.Path.Combine(folder.Path, "preferences.json");
        System.IO.File.WriteAllText(path, """{"AiDenoise":false,"EnhanceMonochrome":false}""");
        var store = new UserPreferencesStore(path);
        Assert.False(store.Current.ComicHd);
        store.Update(current => current with { ComicHd = true });
        store.Save();
        Assert.True(new UserPreferencesStore(path).Current.ComicHd);
    }
}
