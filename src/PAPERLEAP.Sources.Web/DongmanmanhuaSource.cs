using System.Text.RegularExpressions;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed partial class DongmanmanhuaSource : WebSource
{
    private const string MobileUserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";
    private readonly string _mobileBase;

    public override string Id => "dongmanmanhua";
    public override string Name => "咚漫漫画";
    public override Uri Website => new("https://www.dongmanmanhua.cn/");
    public DongmanmanhuaSource() : this(null, null) { }
    public DongmanmanhuaSource(HttpClient? client) : this(client, null) { }
    public DongmanmanhuaSource(HttpClient? client, string? mobileBase) : base("https://www.dongmanmanhua.cn/", client)
    {
        _mobileBase = string.IsNullOrWhiteSpace(mobileBase) ? "https://m.dongmanmanhua.cn/" : mobileBase.TrimEnd('/') + "/";
    }

    protected override bool AllowRedirect(Uri from, Uri to) => base.AllowRedirect(from, to) ||
        to.Scheme == "https" && (to.Host == "dongmanmanhua.cn" || to.Host.EndsWith(".dongmanmanhua.cn", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"title[_]?[Nn]o=(\d+)")]
    private static partial Regex TitleNoRegex();

    [GeneratedRegex(@"episode_no=(\d+)")]
    private static partial Regex EpisodeNoRegex();

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var searching = !string.IsNullOrWhiteSpace(keyword);
            var path = searching
                ? $"search?keyword={Escape(keyword.Trim())}&page={page}"
                : (page == 1 ? "top" : "genres");
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var selector = searching ? ".card_lst li, ul.card_lst > li" : "li";
            var comics = doc.QuerySelectorAll(selector).Select(card =>
            {
                var link = card.QuerySelector("a[href*='title_no='], a[href*='titleNo=']");
                if (link is null) return null;
                var match = TitleNoRegex().Match(Attr(link, "href"));
                if (!match.Success) return null;
                var id = match.Groups[1].Value;
                var title = Clean(card.QuerySelector(".subj")?.TextContent);
                if (title.Length == 0) title = Clean(Attr(link, "title"));
                return title.Length == 0 ? null : new OnlineComic(id, title, Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().DistinctBy(c => c.Id).ToArray();
            if (comics.Length == 0 && !searching && page == 1)
                throw new InvalidDataException("咚漫漫画：书目页面结构已变化或当前线路不可用。");
            var hasMore = searching
                ? doc.QuerySelector($".paginate a[href*='page={page + 1}']") is not null
                : page == 1;
            return new ComicSearchResult(comics, hasMore);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var mobileHeaders = new Dictionary<string, string> { ["User-Agent"] = MobileUserAgent };
        var html = await FetchAsync(settings, $"{_mobileBase}episodeList?titleNo={Escape(comicId)}", cancellationToken, mobileHeaders).ConfigureAwait(false);
        using var doc = Html(html);
        var entries = new List<(OnlineChapter Chapter, int Order)>();
        var seenEpisodes = new HashSet<int>();
        foreach (var item in doc.QuerySelectorAll("[data-href*='episode_no='], a[href*='episode_no=']"))
        {
            var rawHref = Attr(item, "data-href");
            if (rawHref.Length == 0) rawHref = Attr(item, "href");
            if (rawHref.Length == 0) continue;
            var uri = new Uri(new Uri(settings.ApiBaseUrl), rawHref);
            var epMatch = EpisodeNoRegex().Match(uri.Query);
            if (!epMatch.Success || !int.TryParse(epMatch.Groups[1].Value, out var order) || !seenEpisodes.Add(order)) continue;
            var cleanPath = $"{uri.AbsolutePath}?title_no={Escape(comicId)}&episode_no={order}";
            var title = Clean(item.QuerySelector(".sub_title .ellipsis, .sub_title, .subj span, .subj")?.TextContent);
            if (title.Length == 0) title = $"第 {order} 话";
            entries.Add((new OnlineChapter(cleanPath, title, "连载"), order));
        }
        return Chapters(entries.OrderBy(e => e.Order).Select(e => e.Chapter));
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var path = Relative(settings.ApiBaseUrl, chapterId);
        var resolved = new Uri(new Uri(settings.ApiBaseUrl), path);
        using var doc = Html(await FetchAsync(settings, path, cancellationToken, resolved: u => resolved = u).ConfigureAwait(false));
        var images = doc.QuerySelectorAll("#_imageList img._images, #_imageList img")
            .Select(img => Attr(img, "data-url") is { Length: > 0 } dataUrl ? dataUrl : Attr(img, "src"))
            .Where(u => u.Length > 0 && !u.Contains("bg_transparency"))
            .Select(u => Absolute(resolved.AbsoluteUri, u))
            .ToArray();
        return Pages(images, resolved);
    }
}
