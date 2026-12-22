using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidReaderGeometryTests
{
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
