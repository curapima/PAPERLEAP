using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class ManhuaguiSource : WebSource
{
    public override string Id => "manhuagui";
    public override string Name => "漫画柜";
    public override Uri Website => new("https://www.manhuagui.com/");
    public ManhuaguiSource() : this(null) { }
    public ManhuaguiSource(HttpClient? client) : base("https://www.manhuagui.com/", client) { }

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            using var doc = Html(await FetchAsync(settings, string.IsNullOrWhiteSpace(keyword) ? $"list/view_p{page}.html" : $"s/{Escape(keyword.Trim())}_p{page}.html", cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll("#contList > li, .book-result > ul > li").Select(card =>
            {
                var link = card.QuerySelector(".book-detail dt > a, a.bcover");
                var title = Attr(link, "title");
                if (title.Length == 0) title = Clean(link?.TextContent);
                return link is null ? null : new OnlineComic(Relative(settings.ApiBaseUrl, Attr(link, "href")), title, Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().ToArray();
            if (comics.Length == 0 && string.IsNullOrWhiteSpace(keyword)) throw new InvalidDataException("漫画柜：未找到书目，请检查原站访问状态。");
            return new ComicSearchResult(comics, doc.QuerySelector("span.current + a") is not null);
        }, cancellationToken);
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        var chapters = new List<OnlineChapter>();
        foreach (var section in doc.QuerySelectorAll("[id^='chapter-list-']"))
        {
            var name = Clean(section.PreviousElementSibling?.TextContent);
            if (name.Length == 0) name = "章节";
            // Site lists newest first, split across multiple ul blocks.
            chapters.AddRange(section.QuerySelectorAll("li > a.status0").Reverse().Select(a =>
                new OnlineChapter(Relative(settings.ApiBaseUrl, Attr(a, "href")), Attr(a, "title") is { Length: > 0 } t ? t : Clean(a.TextContent), name)));
        }
        return Chapters(chapters);
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var html = await FetchAsync(settings, Relative(settings.ApiBaseUrl, chapterId), cancellationToken).ConfigureAwait(false);
        var data = ScriptData.ObjectArgument(ScriptData.Unpack(html), "SMH.imgData");
        var sl = Required(data, "sl");
        var root = "https://i.hamreus.com" + Text(data, "path");
        return Pages(Required(data, "files").EnumerateArray().Select(f => root + f.GetString() + "?e=" + Escape(Text(sl, "e")) + "&m=" + Escape(Text(sl, "m"))));
    }
}
