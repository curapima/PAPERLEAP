using PAPERLEAP.Rendering;

namespace PAPERLEAP.Tests;

public sealed class MonochromeEnhancerTests
{
    [Theory]
    [InlineData(13, 9, 1)]
    [InlineData(157, 73, 1)]
    [InlineData(1283, 1280, 2)]
    public void SoftInkEdge_GainsContrastWithoutHalosOrChangesToPadding(int width, int height, int spacing)
    {
        var stride = width + 3;
        var pixels = new byte[stride * height];
        var middle = width - 5 * spacing;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[y * stride + x] = Edge(x, middle, spacing);
            }
        }

        var before = pixels.ToArray();
        Assert.True(MonochromeEnhancer.Apply(pixels, width, height, stride, true, default));

        var line = height / 2 * stride;
        Assert.True(pixels[line + middle - 1] < before[line + middle - 1]);
        Assert.True(pixels[line + middle] > before[line + middle]);
        for (var y = 0; y < height; y++)
        {
            var row = pixels.AsSpan(y * stride, stride);
            Assert.Equal(0, row[width]);
            Assert.Equal(20, row[0]);
            Assert.Equal(235, row[width - 1]);
            for (var x = middle - 4 * spacing; x < width; x++)
                Assert.True(row[x] >= row[x - 1]);
        }
    }

    [Fact]
    public void HardInk_ScreentoneAndLowContrastPaper_AreUnchanged()
    {
        const int size = 67;
        foreach (var pattern in new Func<int, int, int>[]
        {
            (x, _) => x < 30 ? 15 : 239,
            (x, y) => (x + y) % 2 == 0 ? 40 : 175,
            (x, y) => x % 4 == 1 && y % 4 == 2 ? 51 : 193,
            (x, y) => 213 + (x * 19 + y * 13) % 19
        })
        {
            var pixels = Enumerable.Range(0, size * size).Select(i => (byte)pattern(i % size, i / size)).ToArray();
            var before = pixels.ToArray();
            Assert.False(MonochromeEnhancer.Apply(pixels, size, size, size, true, default));
            Assert.Equal(before, pixels);
        }
    }

    [Fact]
    public void ColorPagesAreSkippedAndMinorColorOrTransparencySurvivesOnGrayscalePages()
    {
        const int width = 81;
        var pixels = new byte[width * width * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels.AsSpan(i, 3).Fill(Edge(i / 4 % width, 40, 1));
            pixels[i + 3] = 255;
        }

        var mark = (width * 25 + 40) * 4;
        pixels[mark] = 200;
        pixels[mark + 7] = 90;
        var before = pixels.ToArray();
        Assert.True(MonochromeEnhancer.Apply(pixels, width, width, width * 4, false, default));
        Assert.Equal(before[mark..(mark + 8)], pixels[mark..(mark + 8)]);
        Assert.True(pixels[mark + width * 4] > before[mark + width * 4]);

        for (var i = 0; i < before.Length / 4; i += 4) before[i] = 0;
        var color = before.ToArray();
        Assert.False(MonochromeEnhancer.Apply(color, width, width, width * 4, false, default));
        Assert.Equal(before, color);
    }

    [Fact]
    public void CancelledAndOversizedPages_AvoidFilterWork()
    {
        Assert.Throws<OperationCanceledException>(() =>
            MonochromeEnhancer.Apply(new byte[100], 10, 10, 10, true, new CancellationToken(true)));
        Assert.False(MonochromeEnhancer.Apply([], 4100, 4100, 4100, true, default));
    }

    private static byte Edge(int x, int middle, int spacing) =>
        x < middle - 2 * spacing ? (byte)20 :
        x < middle - spacing ? (byte)36 :
        x < middle ? (byte)90 :
        x < middle + spacing ? (byte)165 :
        x < middle + 2 * spacing ? (byte)219 : (byte)235;
}
