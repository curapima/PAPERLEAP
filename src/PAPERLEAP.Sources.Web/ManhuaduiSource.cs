using System.Text.RegularExpressions;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class ManhuaduiSource : WebSource
{
    public override string Id => "manhuadui";
    public override string Name => "漫画堆（待恢复）";
    public override Uri Website => new("https://www.manhuadui.com/");
    public ManhuaduiSource() : this(null) { }
    public ManhuaduiSource(HttpClient? client) : base("https://www.manhuadui.com/", client) { }
    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword) ? $"list/click/?page={page}" : $"search/?keywords={Escape(keyword.Trim())}&page={page}";
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll("#contList > li, li.list-comic").Select(card =>
            {
                var a = card.QuerySelector("p > a, h3 > a");
                return a is null ? null : new OnlineComic(Relative(settings.ApiBaseUrl, Attr(a, "href")), Clean(a.TextContent), Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().ToArray();
            if (comics.Length == 0 && (string.IsNullOrWhiteSpace(keyword) || doc.Title == "Loading..."))
                throw new InvalidDataException("漫画堆当前域名未返回漫画书库，此源尚未恢复可用。请改用其他漫画源。");
            return new ComicSearchResult(comics, doc.QuerySelector("ul.pagination > li.next:not(.disabled)") is not null);
        }, cancellationToken);
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        return Chapters(doc.QuerySelectorAll(".chapter-body, ul[id^='chapter-list-']").SelectMany((section, i) => section.QuerySelectorAll("li > a").Reverse().Select(a =>
            new OnlineChapter(Relative(settings.ApiBaseUrl, Attr(a, "href")), Clean(a.FirstElementChild?.TextContent ?? a.TextContent),
                Clean(section.PreviousElementSibling?.TextContent) is { Length: > 0 } label ? label : $"章节 {i + 1}"))));
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var html = await FetchAsync(settings, Relative(settings.ApiBaseUrl, chapterId), cancellationToken).ConfigureAwait(false);
        var images = ScriptData.Array(html, "chapterImages");
        if (images.All(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")) return Pages(images);
        var path = ScriptData.Variable(html, "chapterPath");
        var config = await FetchAsync(settings, "js/config.js", cancellationToken).ConfigureAwait(false);
        var host = Regex.Match(config, "resHost:[\\s\\S]+?\"?domain\"?\\s*:\\s*\\[\"([^\"]+)\"").Groups[1].Value;
        if (!Uri.TryCreate(host, UriKind.Absolute, out _)) throw new InvalidDataException("漫画堆：未能解析图片服务器。");
        return Pages(images.Select(u => Absolute(host, u.StartsWith('/') ? u : "/" + path + u)));
    }
}
