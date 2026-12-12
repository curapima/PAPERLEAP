using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class MkzhanSource : WebSource
{
    public override string Id => "mkzhan";
    public override string Name => "漫客栈";
    public override Uri Website => new("https://www.mkzhan.com/");
    public MkzhanSource() : this(null) { }
    public MkzhanSource(HttpClient? client) : base("https://comic.mkzcdn.com/", client) { }

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var searching = !string.IsNullOrWhiteSpace(keyword);
            var path = searching
                ? $"search/keyword/?keyword={Escape(keyword.Trim())}&page_num={page}&page_size=24"
                : $"search/filter/?page_num={page}&page_size=24&order=1";
            var root = await JsonAsync(settings, path, cancellationToken).ConfigureAwait(false);
            var code = Text(root, "code");
            if (searching && code == "199")
                return new ComicSearchResult([], false);
            if (code != "200")
                throw new InvalidDataException($"漫客栈：请求未成功（{Text(root, "message")}）。");
            var data = Required(root, "data");
            var list = Required(data, "list");
            var comics = list.EnumerateArray().Select(c =>
            {
                var id = Text(c, "comic_id");
                var title = Clean(Text(c, "title"));
                var cover = Text(c, "cover");
                return id.Length == 0 || title.Length == 0 ? null : new OnlineComic(id, title, cover.Length > 0 ? cover : null);
            }).OfType<OnlineComic>().ToArray();
            var total = Number(data, "count", -1);
            var hasMore = total >= 0 ? page * 24 < total : comics.Length >= 24;
            return new ComicSearchResult(comics, hasMore);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var root = await JsonAsync(Settings, $"chapter/v1/?comic_id={Escape(comicId)}", cancellationToken).ConfigureAwait(false);
        if (Text(root, "code") != "200")
            throw new InvalidDataException($"漫客栈：无法读取目录（{Text(root, "message")}）。");
        var data = Required(root, "data");
        if (data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("漫客栈：目录数据格式异常。");
        return Chapters(data.EnumerateArray().Select(c =>
        {
            var id = Text(c, "chapter_id");
            if (id.Length == 0) return null;
            var locked = Text(c, "is_vip") == "1";
            var title = Clean(Text(c, "title"));
            return new OnlineChapter(id, (locked ? "🔒 " : "") + (title.Length > 0 ? title : id), "章节");
        }).OfType<OnlineChapter>());
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var path = $"chapter/content/v1/?comic_id={Escape(comicId)}&chapter_id={Escape(chapterId)}&format=1&quality=1&sign=&type=1&uid=";
        var root = await JsonAsync(Settings, path, cancellationToken).ConfigureAwait(false);
        if (Text(root, "code") != "200")
            throw new InvalidDataException($"漫客栈：无法读取本章（{Text(root, "message")}），付费或会员章节请前往原站阅读。");
        var data = Required(root, "data");
        if (!data.TryGetProperty("page", out var pageArray) || pageArray.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("漫客栈：本章为付费或会员章节，暂无法匿名读取。");
        var urls = pageArray.EnumerateArray()
            .Select(p => Text(p, "image"))
            .Where(u => u.Length > 0)
            .ToArray();
        return Pages(urls, Website);
    }
}
