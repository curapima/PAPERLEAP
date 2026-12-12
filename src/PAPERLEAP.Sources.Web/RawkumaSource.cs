using System.Net;
using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class RawkumaSource : WebSource
{
    private const int SitePageSize = 20;
    public override string Id => "rawkuma";
    public override string Name => "Rawkuma（日文生肉）";
    public override Uri Website => new("https://rawkuma.net/");
    public RawkumaSource() : this(null) { }
    public RawkumaSource(HttpClient? client) : base("https://rawkuma.net/", client) { }

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword)
                ? $"wp-json/wp/v2/manga?page={page}&per_page={SitePageSize}&_embed"
                : $"wp-json/wp/v2/manga?search={Escape(keyword.Trim())}&page={page}&per_page={SitePageSize}&_embed";
            var root = await JsonAsync(settings, path, cancellationToken).ConfigureAwait(false);
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Rawkuma：书目接口格式已变化。");
            var comics = root.EnumerateArray().Select(item =>
            {
                var id = Text(item, "id");
                var titleObj = item.TryGetProperty("title", out var t) ? t : default;
                var title = Clean(WebUtility.HtmlDecode(Text(titleObj, "rendered")));
                string? cover = null;
                if (item.TryGetProperty("_embedded", out var embedded)
                    && embedded.ValueKind == JsonValueKind.Object
                    && embedded.TryGetProperty("wp:featuredmedia", out var media)
                    && media.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in media.EnumerateArray())
                    {
                        var src = Text(m, "source_url");
                        if (src.Length > 0) { cover = src; break; }
                    }
                }
                return id.Length == 0 || title.Length == 0 ? null : new OnlineComic(id, title, cover);
            }).OfType<OnlineComic>().ToArray();
            return new ComicSearchResult(comics, comics.Length >= SitePageSize);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, $"wp-admin/admin-ajax.php?manga_id={Escape(comicId)}&page=1&action=chapter_list", cancellationToken).ConfigureAwait(false));
        var items = doc.QuerySelectorAll("#chapter-list [data-chapter-number], #chapter-list a[href]");
        var chapters = new List<OnlineChapter>();
        foreach (var el in items.Reverse())
        {
            var link = el.LocalName == "a" ? el : el.QuerySelector("a[href]");
            if (link is null) continue;
            var href = Attr(link, "href");
            if (href.Length == 0) continue;
            var title = Clean(link.QuerySelector("span")?.TextContent);
            if (title.Length == 0)
            {
                var num = Attr(el, "data-chapter-number");
                title = num.Length > 0 ? $"Chapter {num}" : Clean(link.TextContent);
            }
            chapters.Add(new OnlineChapter(Relative(settings.ApiBaseUrl, href), title, "章节"));
        }
        return Chapters(chapters);
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var path = Relative(settings.ApiBaseUrl, chapterId);
        using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
        var urls = doc.QuerySelectorAll("[data-image-data] img")
            .Select(img => Attr(img, "src") is { Length: > 0 } src ? src : Attr(img, "data-src"))
            .Where(u => u.Length > 0)
            .Select(u => Absolute(settings.ApiBaseUrl, u))
            .ToArray();
        return Pages(urls, new Uri(new Uri(settings.ApiBaseUrl), path));
    }
}
