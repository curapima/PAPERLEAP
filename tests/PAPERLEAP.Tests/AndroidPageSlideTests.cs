using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidPageSlideTests
{
    [Theory]
    [InlineData(false, false, 3, -1)]
    [InlineData(false, true, 3, 1)]
    [InlineData(false, true, 0, -1)]
    [InlineData(false, false, 0, 1)]
    [InlineData(true, false, 3, -1)]
    [InlineData(true, true, 3, -1)]
    [InlineData(true, true, 0, 1)]
    public void AdjacentSpreads_SlideTogetherInReadingDirection(bool vertical, bool rtl, int target, int sign)
    {
        var cover = new ReaderGeometry(1200, 800, .5f, 0, 2, false);
        var pair = new ReaderGeometry(1200, 800, .5f, .5f, 2, false);
        var slide = new PageTurn(1, vertical).SlideTo(target, rtl, vertical ? 800 : 1200, 1, pair, cover, 0);
        Assert.Equal(vertical, slide.Vertical);
        Assert.Equal(vertical ? 800 : 830, slide.Strip);
        Assert.Equal(-sign * slide.Strip, slide.Incoming);
        for (var ms = 0; ms <= 90; ms += 15) Assert.True(slide.Advance(ms));
        Assert.Equal(sign * slide.Strip / 2, slide.Offset);
        Assert.Equal(-slide.Offset, slide.Incoming);
        for (var ms = 105; ms < 180; ms += 15) Assert.True(slide.Advance(ms));
        Assert.False(slide.Advance(180));
        Assert.Equal(0, slide.Incoming);
    }

    [Fact]
    public void ShortOrCancelledDrag_ReturnsToCenterAndReadyPagePicksUpMotion()
    {
        Assert.Equal(0, PageSlide.DragOffset(5, 8, 900));
        var drag = PageSlide.DragOffset(-100, 8, 900);
        Assert.InRange(drag, -92, -1);
        Assert.InRange(PageSlide.DragOffset(1500, 8, 900), 0, 300);
        var rebound = new PageSlide(false, drag);
        Assert.True(rebound.Advance(1000));
        Assert.True(rebound.Advance(1016));
        Assert.InRange(rebound.Offset, drag, 0);
        var page = new ReaderGeometry(900, 1200, .75f, 0, 2, false);
        var slide = new PageTurn(0, false).SlideTo(1, false, 900, 1, page, page, rebound.Offset);
        Assert.Equal(rebound.Offset, slide.Offset);
        Assert.False(rebound.Advance(1150));
        Assert.Equal(0, rebound.Offset);
    }

    [Fact]
    public void DelayedFrame_LimitsJumpAndFinishesWithinFortyExtraMilliseconds()
    {
        var slide = new PageSlide(false, 0, 100);
        Assert.True(slide.Advance(2000));
        Assert.True(slide.Advance(2040));
        Assert.InRange(slide.Offset, 1, 4);
        Assert.False(slide.Advance(2220));
    }

    [Fact]
    public void RapidTurnsAndUnpaintedOrigins_SkipTheSlide()
    {
        var turn = new PageTurn(3, false);
        Assert.False(turn.CanAnimate(3, 100));
        Assert.False(turn.CanAnimate(1, 300));
        Assert.True(turn.CanAnimate(3, 150));
    }
}
