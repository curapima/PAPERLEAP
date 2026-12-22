using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidReaderGeometryTests
{
    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(false, .055f, 59)]
    [InlineData(true, .055f, 59)]
    [InlineData(true, .3f, 162)]
    public void PortraitMargin_UsesScreenWidthOnBothSides(bool fitWidth, float margin, int expected)
    {
        var area = new ReaderGeometry(1080, 2400, .7f, 0, 8, fitWidth, .15f, margin);
        area.ZoomAt(2, 125, 800);
        area.Pan(-300, 0);
        area.ZoomAt(.5f, 125, 800);
        Assert.Equal(expected, area.Left, .001f);
        Assert.Equal(expected, 1080 - area.Left - area.FirstWidth, .001f);
    }

    [Fact]
    public void PortraitLongPage_FitsHeightOrScrollsWithEqualMargins()
    {
        var whole = new ReaderGeometry(1000, 2000, .25f, 0, 2, false, portraitMargin: .1f);
        Assert.Equal(2000, whole.Height);
        Assert.Equal(250, whole.Left);
        var wide = new ReaderGeometry(1000, 2000, .25f, 0, 2, true, portraitMargin: .1f);
        Assert.Equal(0, wide.Top);
        wide.Pan(400, -600);
        var changed = new ReaderGeometry(1000, 2000, .25f, 0, 2, true, portraitMargin: .05f);
        changed.RestoreFocus(wide);
        Assert.Equal(50, changed.Left);
        Assert.Equal(-800, changed.Top);
    }

    [Fact]
    public void PortraitMargin_DoesNotAffectLandscapeOrSpreadGutter()
    {
        var landscape = new ReaderGeometry(1800, 1000, 1, 1, 8, false, .1f, .15f);
        Assert.Equal(796, landscape.Height);
        Assert.Equal(100, landscape.Left);
        var portrait = new ReaderGeometry(1000, 1800, .5f, .5f, 8, false, .1f, .15f);
        Assert.Equal(150, portrait.Left);
        Assert.Equal(8, portrait.SecondLeft - portrait.Left - portrait.FirstWidth);
        Assert.Equal(850, portrait.SecondLeft + portrait.SecondWidth);
    }

    [Theory]
    [InlineData(0, 48)]
    [InlineData(12, 0)]
    public void PortraitSafeInsets_MirrorLargerObstructionOnlyWhileReading(int left, int right)
    {
        int side = Math.Max(left, right);
        Assert.Equal((side, side), ReaderGeometry.SafeSides(true, left, right));
        Assert.Equal((left, right), ReaderGeometry.SafeSides(false, left, right));
    }

    [Theory]
    [InlineData(20, 0, true)]
    [InlineData(0, 20, true)]
    [InlineData(10, 20, false)]
    [InlineData(1, 0, false)]
    [InlineData(0, 31, false)]
    [InlineData(0, 0, false)]
    public void BindingMargin_OnlyRemovesBlankColumnsOnOneSideInPortrait(int left, int right, bool trim)
    {
        const int width = 200, height = 300;
        var edges = PageEdges.Measure(width, height, (pixels, start, count) =>
        {
            Array.Fill(pixels, -1);
            // A single non-white pixel anywhere in the column must be preserved.
            for (int x = 0; x < count; x++)
                if (start + x >= left && start + x < width - right)
                    pixels[(height - 1) * count + x] = unchecked((int)0xfffefefe);
        });
        Assert.Equal(trim ? new PageEdges(left / 200f, right / 200f) : default, edges);
        var area = new ReaderGeometry(900, 1800, 2f / 3, 0, 2, true, 0, .1f, edges);
        Assert.Equal(90, area.Left, .001f);
        Assert.Equal(trim ? 1200 : 1080, area.Height, .001f);
        Assert.Equal(default, new ReaderGeometry(1800, 900, .6f, 0, 2, true, edges: edges).Edges);
        Assert.Equal(default, new ReaderGeometry(900, 1800, .6f, .6f, 2, true, edges: edges).Edges);
    }

    [Fact]
    public void ViewportResize_KeepsZoomedPositionAndFitWidthScroll()
    {
        var area = new ReaderGeometry(800, 1000, .25f, 0, 2, true);
        area.Pan(0, -1200);
        var bigger = new ReaderGeometry(800, 1400, .25f, 0, 2, true);
        bigger.RestoreFocus(area);
        Assert.Equal(-1000, bigger.Top);
        bigger.ZoomAt(2, 400, 700);
        area.RestoreFocus(bigger);
        Assert.Equal(2, area.Zoom);
        Assert.Equal(-400, area.Left);
        Assert.Equal(-2900, area.Top);
    }

    [Fact]
    public void Spread_FitsBothPagesAndGutterAtCommonHeight()
    {
        var area = new ReaderGeometry(1510, 1200, 0.5f, 1, 10, false);
        Assert.Equal(1000, area.Height);
        Assert.Equal(100, area.Top);
        Assert.Equal(500, area.FirstWidth);
        Assert.Equal(510, area.SecondLeft);
        Assert.Equal(1510, area.SecondLeft + area.SecondWidth);
    }

    [Fact]
    public void FitWidth_LongPageStartsAtTopAndStopsAtBottom()
    {
        var area = new ReaderGeometry(1000, 1800, 0.25f, 0, 8, true);
        Assert.Equal(0, area.Top);
        area.Pan(-500, -9000);
        Assert.Equal(0, area.Left);
        Assert.Equal(1800, area.Top + area.Height);
    }

    [Fact]
    public void Zoom_PreservesFocusAndCannotLeaveEmptyGutters()
    {
        var area = new ReaderGeometry(1000, 1000, 1, 0, 0, false);
        area.ZoomAt(2, 250, 750);
        Assert.Equal(-250, area.Left);
        Assert.Equal(-750, area.Top);
        area.Pan(-4000, 4000);
        Assert.Equal(-1000, area.Left);
        Assert.Equal(0, area.Top);
        area.ZoomAt(0.1f, 0, 0);
        Assert.Equal(1, area.Zoom);
        Assert.Equal(0, area.Left);
        Assert.Equal(0, area.Top);
    }
}
