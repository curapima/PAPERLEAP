using System.Text.RegularExpressions;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class BaoziSource : WebSource
{
    public override string Id => "baozimh";
    public override string Name => "包子漫画";
    public override Uri Website => new("https://cn.twmanga.com/");
    public BaoziSource() : this(null) { }
    public BaoziSource(HttpClient? client) : base("https://cn.twmanga.com/", client) { }
    protected override bool AllowRedirect(Uri from, Uri to) => base.AllowRedirect(from, to) ||
        to.Scheme == "https" && new[] { "baozimh.com", "twmanga.com", "twbzmg.com", "czmanga.com", "webmota.com", "kukuc.co", "dinnerku.com" }
            .Any(domain => to.Host == domain || to.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword) ? $"classify?page={page}" : "search?q=" + Escape(keyword.Trim());
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll(".comics-card").Select(card =>
            {
                var link = card.QuerySelector("a.comics-card__poster");
                var title = Clean(card.QuerySelector(".comics-card__title")?.TextContent);
                if (title.Length == 0) title = Attr(link, "title");
                var href = Attr(link, "href");
                return href.Length == 0 || title.Length == 0 || title.Contains("{{") ? null :
                    new OnlineComic(Relative(settings.ApiBaseUrl, href), title, Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().DistinctBy(c => c.Id).ToArray();
            if (comics.Length == 0 && string.IsNullOrWhiteSpace(keyword)) throw new InvalidDataException("包子漫画：书目页面结构已变化。");
            return new ComicSearchResult(comics, string.IsNullOrWhiteSpace(keyword) && comics.Length >= 36);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        var title = doc.QuerySelectorAll(".section-title").FirstOrDefault(e => e.TextContent.Contains("章节目录") || e.TextContent.Contains("章節目錄"));
        var container = title?.ParentElement;
        var links = (container?.QuerySelectorAll(".comics-chapters a") ?? doc.QuerySelectorAll(".comics-chapters a"));
        int Slot(string href, string name)
        {
            var match = Regex.Match(href, name + @"=(\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : int.MaxValue;
        }
        return Chapters(links.Where(a => Attr(a, "href").Length > 0)
            .OrderBy(a => Slot(Attr(a, "href"), "section_slot")).ThenBy(a => Slot(Attr(a, "href"), "chapter_slot")).Select(a =>
            new OnlineChapter(Attr(a, "href"), Clean(a.TextContent), "章节")));
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var next = new Uri(new Uri(settings.ApiBaseUrl), chapterId);
        var visited = new HashSet<string>();
        var images = new List<string>();
        for (var part = 0; part < 100; part++)
        {
            if (!visited.Add(next.AbsoluteUri)) throw new InvalidDataException("包子漫画：章节分页循环。");
            using var doc = Html(await FetchAsync(settings, next.AbsoluteUri, cancellationToken, resolved: uri => next = uri).ConfigureAwait(false));
            images.AddRange(doc.QuerySelectorAll(".comic-contain amp-img, .comic-contain img, .comic-article img, .chapter-img img, .chapter-img amp-img")
                .Select(img => Attr(img, "data-src") is { Length: > 0 } data ? data : Attr(img, "src"))
                .Where(s => s.Length > 0 && !s.Contains("/cover/") && !s.Contains("loading.gif"))
                .Select(s => NormalizeImageHost(Absolute(next.AbsoluteUri, s))));
            var link = doc.QuerySelectorAll("a[href]").FirstOrDefault(a => Clean(a.TextContent) is "下一页" or "下一頁");
            if (link is null) return Pages(images.Distinct(StringComparer.Ordinal), next);
            var following = new Uri(next, Attr(link, "href"));
            // Only follow another part of this chapter; never silently append the next chapter.
            var stem = Regex.Replace(next.AbsolutePath, @"(?<=/\d+_\d+)_\d+(?=\.html$)", "");
            var followingStem = Regex.Replace(following.AbsolutePath, @"(?<=/\d+_\d+)_\d+(?=\.html$)", "");
            if (following.Host != next.Host || followingStem != stem)
                throw new InvalidDataException("包子漫画：无法确认章节下一页，请更新图源。");
            next = following;
        }
        throw new InvalidDataException("包子漫画：章节分页数量异常。");
    }

    private static string NormalizeImageHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.Host.Equals("s1.bzcdn.net", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("s1.baozicdn.com", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Host = "as-rsa1-usla.baozicdn.com", Port = -1 };
            return builder.Uri.AbsoluteUri;
        }
        return url;
    }
}
