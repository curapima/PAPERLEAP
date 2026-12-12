using System.Text.RegularExpressions;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed partial class WeebCentralSource : WebSource
{
    private const int SitePageSize = 32;
    public override string Id => "weebcentral";
    public override string Name => "WeebCentral";
    public override Uri Website => new("https://weebcentral.com/");
    public WeebCentralSource() : this(null) { }
    public WeebCentralSource(HttpClient? client) : base("https://weebcentral.com/", client) { }

    [GeneratedRegex(@"/series/([^/?#]+)")]
    private static partial Regex SeriesIdRegex();

    [GeneratedRegex(@"/chapters/([^/?#]+)")]
    private static partial Regex ChapterIdRegex();

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var siteOffset = (page - 1) * SitePageSize;
            var searching = !string.IsNullOrWhiteSpace(keyword);
            var path = searching
                ? $"search/data?limit={SitePageSize}&offset={siteOffset}&text={Escape(keyword.Trim())}&sort=Best+Match&order=Descending&display_mode=Full+Display"
                : $"search/data?limit={SitePageSize}&offset={siteOffset}&sort=Popularity&order=Descending&display_mode=Full+Display";
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll("article.bg-base-300").Select(card =>
            {
                var link = card.QuerySelector("a[href*='/series/']");
                if (link is null) return null;
                var match = SeriesIdRegex().Match(Attr(link, "href"));
                if (!match.Success) return null;
                var id = match.Groups[1].Value;
                var title = Clean(card.QuerySelector("a.link[href*='/series/']")?.TextContent);
                if (title.Length == 0)
                {
                    var alt = Attr(card.QuerySelector("img"), "alt");
                    title = alt.EndsWith(" cover", StringComparison.OrdinalIgnoreCase) ? alt[..^6].Trim() : alt;
                }
                var cover = Cover(card, settings.ApiBaseUrl);
                if (cover.Length == 0)
                    cover = Absolute(settings.ApiBaseUrl, Attr(card.QuerySelector("picture source"), "srcset"));
                return title.Length == 0 ? null : new OnlineComic(id, title, cover.Length > 0 ? cover : null);
            }).OfType<OnlineComic>().DistinctBy(c => c.Id).ToArray();
            if (comics.Length == 0 && !searching && page == 1)
                throw new InvalidDataException("WeebCentral：书目页面结构已变化或当前线路不可用。");
            var hasMore = doc.QuerySelector("button[hx-get*='offset=']") is not null;
            return new ComicSearchResult(comics, hasMore);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, $"series/{Escape(comicId)}/full-chapter-list", cancellationToken).ConfigureAwait(false));
        var chapters = doc.QuerySelectorAll("a[href*='/chapters/']").Reverse().Select(a =>
        {
            var match = ChapterIdRegex().Match(Attr(a, "href"));
            if (!match.Success) return null;
            var id = match.Groups[1].Value;
            var title = Clean(a.QuerySelector("span.grow > span")?.TextContent);
            if (title.Length == 0) title = Clean(a.TextContent);
            return new OnlineChapter(id, title.Length > 0 ? title : id, "章节");
        }).OfType<OnlineChapter>();
        return Chapters(chapters);
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var path = $"chapters/{Escape(chapterId)}/images?is_prev=False&current_page=1&reading_style=long_strip";
        using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
        var urls = doc.QuerySelectorAll("img[src]")
            .Select(img => Attr(img, "src"))
            .Where(u => u.Length > 0 && !u.Contains("/static/"))
            .Select(u => Absolute(settings.ApiBaseUrl, u))
            .ToArray();
        return Pages(urls, new Uri(Website, $"chapters/{Escape(chapterId)}"));
    }
}
