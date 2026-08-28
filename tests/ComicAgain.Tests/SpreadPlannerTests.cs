using ComicAgain.Domain;

namespace ComicAgain.Tests;

public sealed class SpreadPlannerTests
{
    [Fact]
    public void Cover_IsAlone_InMangaDoublePageMode()
    {
        var spread = SpreadPlanner.Create(0, 10, ReaderMode.DoublePage, rightToLeft: true, keepCoverSingle: true);

        Assert.Equal(0, spread.AnchorPage);
        Assert.Equal(new[] { 0 }, spread.VisualPages);
    }

    [Fact]
    public void MangaSpread_IsVisuallyReversed()
    {
        var spread = SpreadPlanner.Create(1, 10, ReaderMode.DoublePage, rightToLeft: true, keepCoverSingle: true);

        Assert.Equal(1, spread.AnchorPage);
        Assert.Equal(new[] { 2, 1 }, spread.VisualPages);
    }

    [Fact]
    public void LastOddPage_IsAlone()
    {
        var spread = SpreadPlanner.Create(9, 10, ReaderMode.DoublePage, rightToLeft: true, keepCoverSingle: true);

        Assert.Equal(9, spread.AnchorPage);
        Assert.Equal(new[] { 9 }, spread.VisualPages);
    }

    [Fact]
    public void Navigation_RespectsSingleCover()
    {
        Assert.Equal(1, SpreadPlanner.NextAnchor(0, 10, ReaderMode.DoublePage, keepCoverSingle: true));
        Assert.Equal(3, SpreadPlanner.NextAnchor(1, 10, ReaderMode.DoublePage, keepCoverSingle: true));
        Assert.Equal(1, SpreadPlanner.PreviousAnchor(3, ReaderMode.DoublePage, keepCoverSingle: true));
        Assert.Equal(0, SpreadPlanner.PreviousAnchor(1, ReaderMode.DoublePage, keepCoverSingle: true));
    }

    [Fact]
    public void SinglePageNavigation_AdvancesOnePage()
    {
        Assert.Equal(6, SpreadPlanner.NextAnchor(5, 10, ReaderMode.SinglePage, keepCoverSingle: true));
        Assert.Equal(4, SpreadPlanner.PreviousAnchor(5, ReaderMode.SinglePage, keepCoverSingle: true));
    }
}
