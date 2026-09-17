using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class ManhuarenSource : WebSource
{
    public override string Id => "manhuaren";
    public override string Name => "漫画人";
    public override Uri Website => new("https://www.manhuaren.com/");
    public ManhuarenSource() : this(null) { }
    public ManhuarenSource(HttpClient? client) : base("https://www.manhuaren.com/", client) { }

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword) ? $"manhua-list-p{page}/" : $"search?title={Escape(keyword.Trim())}&page={page}&language=1";
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll(".manga-list-2 > li, .book-list > li").Select(card =>
            {
                var a = card.QuerySelector(".manga-list-2-title > a, .book-list-info > a");
                if (a is null) return null;
                var href = Relative(settings.ApiBaseUrl, Attr(a, "href")).Split('?')[0];
                var title = Clean(a.QuerySelector(".book-list-info-title")?.TextContent ?? a.TextContent);
                return new OnlineComic(href, title, Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().ToArray();
            if (comics.Length == 0 && string.IsNullOrWhiteSpace(keyword) && page == 1)
                throw new InvalidDataException("漫画人：原站书目结构已变化或当前线路不可用。");
            // The mobile site loads subsequent pages through scrolling, without a next-page link.
            return new ComicSearchResult(comics, comics.Length >= 20);
        }, cancellationToken);
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        var chapters = new List<OnlineChapter>();
        foreach (var section in doc.QuerySelectorAll(".detail-list-select"))
        {
            var group = section.Id?.Split('-').Last() switch { "1" => "连载", "2" => "单行本", "3" => "番外", _ => "章节" };
            chapters.AddRange(section.QuerySelectorAll("a.chapteritem").Reverse().Select(a =>
                new OnlineChapter(Relative(settings.ApiBaseUrl, Attr(a, "href")), Clean(a.TextContent), group)));
        }
        return Chapters(chapters);
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var path = Relative(settings.ApiBaseUrl, chapterId);
        var html = await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false);
        return Pages(ScriptData.Array(ScriptData.Unpack(html), "newImgs"), new Uri(new Uri(settings.ApiBaseUrl), path));
    }
}
