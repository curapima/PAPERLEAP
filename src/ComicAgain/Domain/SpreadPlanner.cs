namespace ComicAgain.Domain;

public static class SpreadPlanner
{
    public static PageSpread Create(
        int requestedPage,
        int pageCount,
        ReaderMode mode,
        bool rightToLeft,
        bool keepCoverSingle)
    {
        if (pageCount <= 0)
        {
            return new PageSpread(0, Array.Empty<int>());
        }

        var page = Math.Clamp(requestedPage, 0, pageCount - 1);
        if (mode == ReaderMode.SinglePage)
        {
            return new PageSpread(page, new[] { page });
        }

        var anchor = NormalizeDoublePageAnchor(page, keepCoverSingle);
        var logicalPages = keepCoverSingle && anchor == 0
            ? new[] { 0 }
            : anchor + 1 < pageCount
            ? new[] { anchor, anchor + 1 }
            : new[] { anchor };

        if (rightToLeft && logicalPages.Length == 2)
        {
            Array.Reverse(logicalPages);
        }

        return new PageSpread(anchor, logicalPages);
    }

    public static int NextAnchor(
        int currentPage,
        int pageCount,
        ReaderMode mode,
        bool keepCoverSingle)
    {
        if (pageCount <= 0)
        {
            return 0;
        }

        if (mode == ReaderMode.SinglePage)
        {
            return Math.Min(currentPage + 1, pageCount - 1);
        }

        var anchor = NormalizeDoublePageAnchor(currentPage, keepCoverSingle);
        var next = keepCoverSingle && anchor == 0 ? 1 : anchor + 2;
        return next < pageCount ? next : anchor;
    }

    public static int PreviousAnchor(
        int currentPage,
        ReaderMode mode,
        bool keepCoverSingle)
    {
        if (mode == ReaderMode.SinglePage)
        {
            return Math.Max(0, currentPage - 1);
        }

        var anchor = NormalizeDoublePageAnchor(currentPage, keepCoverSingle);
        if (keepCoverSingle && anchor <= 1)
        {
            return 0;
        }

        return Math.Max(0, anchor - 2);
    }

    private static int NormalizeDoublePageAnchor(int page, bool keepCoverSingle)
    {
        if (keepCoverSingle)
        {
            return page == 0 ? 0 : 1 + ((page - 1) / 2 * 2);
        }

        return page / 2 * 2;
    }
}
