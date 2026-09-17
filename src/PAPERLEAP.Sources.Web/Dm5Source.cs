using System.Globalization;
using System.Text.RegularExpressions;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public class Dm5Source : WebSource
{
    public override string Id => "dm5";
    public override string Name => "DM5 动漫屋";
    public override Uri Website => new("https://www.dm5.com/");
    protected virtual bool IsMangaBz => false;
    public Dm5Source() : this(null) { }
    public Dm5Source(HttpClient? client) : this("https://www.dm5.com/", client) { }
    protected Dm5Source(string url, HttpClient? client) : base(url, client) { }

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword) ? $"{(IsMangaBz ? "manga" : "manhua")}-list-p{page}/" : $"search?title={Escape(keyword.Trim())}&language=1&page={page}";
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll("ul.mh-list > li, .banner_detail_form").Select(card =>
            {
                var link = card.QuerySelector("h2 a, .title > a");
                return link is null ? null : new OnlineComic(Relative(settings.ApiBaseUrl, Attr(link, "href")), Clean(link.TextContent), Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().ToArray();
            if (comics.Length == 0 && string.IsNullOrWhiteSpace(keyword)) throw new InvalidDataException($"{Name}：书目页面结构已变化。");
            return new ComicSearchResult(comics, doc.QuerySelectorAll(".page-pagination a").Any(a => Clean(a.TextContent) is ">" or "下一页"));
        }, cancellationToken);
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        if (doc.QuerySelector(".warning-bar") is { } warning) throw new InvalidDataException(Clean(warning.TextContent));
        var container = doc.QuerySelector("#chapterlistload") ?? throw new InvalidDataException($"{Name}：目录不可用，请在原站检查权限。");
        var sections = container.Children.Where(c => c.LocalName == "ul").ToArray();
        var names = doc.QuerySelectorAll(".detail-list-title > a.block").Select(a => Clean(a.TextContent).Split('（')[0]).ToArray();
        var chapters = new List<OnlineChapter>();
        var ascending = Clean(doc.QuerySelector(".detail-list-title a.order")?.TextContent) == "正序";
        var groups = sections.Length > 0 ? sections : [container];
        for (var i = 0; i < groups.Length; i++)
        {
            var links = groups[i].QuerySelectorAll("a[href]").Where(a => Regex.IsMatch(Attr(a, "href"), @"/m\d+/?"));
            if (!ascending) links = links.Reverse();
            chapters.AddRange(links.Select(a => new OnlineChapter(Relative(settings.ApiBaseUrl, Attr(a, "href")),
                (a.QuerySelector(".detail-lock, .view-lock") is null ? "" : "🔒 ") + Clean(a.QuerySelector("p.title")?.TextContent ?? a.TextContent),
                i < names.Length ? names[i] : "章节")));
        }
        return Chapters(chapters);
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var path = Relative(settings.ApiBaseUrl, chapterId);
        var html = await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false);
        using var doc = Html(html);
        var referer = new Uri(new Uri(settings.ApiBaseUrl), path);
        var direct = doc.QuerySelectorAll("#barChapter > img.load-src").Select(i => Absolute(settings.ApiBaseUrl, Attr(i, "data-src"))).Where(u => u.Length > 0).ToArray();
        if (direct.Length > 0) return Pages(direct, referer);
        var prefix = IsMangaBz ? "MANGABZ" : "DM5";
        var count = int.Parse(ScriptData.Variable(html, prefix + "_IMAGE_COUNT"), CultureInfo.InvariantCulture);
        if (count is <= 0 or > 2000) throw new InvalidDataException($"{Name}：章节页数无效或需要购买权限。");
        var cid = ScriptData.Variable(html, prefix + "_CID");
        var urls = new List<string>();
        for (var page = 1; page <= count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var endpoint = IsMangaBz ? $"chapterimage.ashx?cid={cid}&page={page}" :
                $"chapterfun.ashx?cid={cid}&page={page}&key=&language=1&gtk=6&_cid={cid}&_mid={ScriptData.Variable(html, "DM5_MID")}&_dt={Escape(ScriptData.Variable(html, "DM5_VIEWSIGN_DT"))}&_sign={Escape(ScriptData.Variable(html, "DM5_VIEWSIGN"))}";
            var script = ScriptData.Unpack(await FetchAsync(settings, path.TrimEnd('/') + "/" + endpoint, cancellationToken,
                new Dictionary<string, string> { ["Referer"] = referer.AbsoluteUri }).ConfigureAwait(false));
            var host = ScriptData.Variable(script, "pix");
            var files = ScriptData.Array(script, "pvalue");
            var suffixMatch = Regex.Match(script, "pix\\s*\\+\\s*pvalue\\[i\\]\\s*\\+\\s*(\"(?:\\\\.|[^\"])*\"|'(?:\\\\.|[^'])*')");
            var suffix = suffixMatch.Success ? ScriptData.StringValue(suffixMatch.Groups[1].Value) : "";
            if (files.Length == 0) throw new InvalidDataException($"{Name}：原站未返回图片，章节可能需要登录或购买。");
            var batch = files.Take(count - page + 1).Select(f => f.StartsWith("https://") || f.StartsWith("http://") ? f : f.StartsWith("//") ? "https:" + f : host + f + suffix).ToArray();
            urls.AddRange(batch);
            page += batch.Length;
            if (page <= count) await Task.Delay(220, cancellationToken).ConfigureAwait(false);
        }
        return Pages(urls, referer);
    }
}

public sealed class MangaBzSource : Dm5Source
{
    public override string Id => "mangabz";
    public override string Name => "MangaBZ";
    public override Uri Website => new("https://mangabz.com/");
    protected override bool IsMangaBz => true;
    public MangaBzSource() : this(null) { }
    public MangaBzSource(HttpClient? client) : base("https://mangabz.com/", client) { }
}
