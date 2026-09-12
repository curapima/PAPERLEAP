using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Zaimanhua;

public sealed class ZaimanhuaSource : JsonComicSource
{
    public override string Id => "zaimanhua";
    public override string Name => "再漫画";
    public override Uri Website => new("https://www.zaimanhua.com/");
    public override string AuthorizationScheme => "Bearer";
    public ZaimanhuaSource() : this(null) { }
    public ZaimanhuaSource(HttpClient? client) : base("https://m.zaimanhua.com/api/app/v1/", client) { }

    private async Task<JsonElement> QueryAsync(SourceConnectionSettings settings, string path, CancellationToken token)
    {
        var root = await GetJsonAsync(settings, path + (path.Contains('?') ? "&" : "?") + "_v=15", token).ConfigureAwait(false);
        if (Number(root, "errno", -1) != 0)
            throw new InvalidDataException($"再漫画：请求未成功（{Text(root, "errno")}），请在源设置检查登录令牌或稍后重试。");
        return Required(root, "data", JsonValueKind.Object);
    }

    public override async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        var settings = Settings;
        var comics = new List<OnlineComic>();
        var position = offset;
        var hasMore = false;
        // Translate the offset contract even when a caller's offset is not page-aligned.
        while (comics.Count < limit)
        {
            var popular = string.IsNullOrWhiteSpace(keyword);
            var path = popular ? "comic/filter/list?sortType=2" : "search/index?source=0&keyword=" + Escape(keyword.Trim());
            var result = await QueryAsync(settings, $"{path}&page={position / limit + 1}&size={limit}", cancellationToken).ConfigureAwait(false);
            var items = Required(result, popular ? "comicList" : "list", JsonValueKind.Array).EnumerateArray().ToArray();
            var skip = position % limit;
            var take = Math.Min(limit - comics.Count, Math.Max(0, items.Length - skip));
            comics.AddRange(items.Skip(skip).Take(take).Select(c => new OnlineComic(Text(c, "id"),
                Text(c, "title") is { Length: > 0 } title ? title : Text(c, "name"), Text(c, "cover"))));
            position += take;
            var total = Number(result, popular ? "totalNum" : "total", -1);
            hasMore = take > 0 && (total >= 0 ? position < total : skip + take < items.Length || items.Length == limit);
            if (!hasMore || take == 0) break;
        }
        return new(comics, hasMore);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var wrapper = await QueryAsync(Settings, "comic/detail/" + Escape(comicId), cancellationToken).ConfigureAwait(false);
        var detail = Required(wrapper, "data", JsonValueKind.Object);
        var chapters = new List<OnlineChapter>();
        foreach (var group in Required(detail, "chapters", JsonValueKind.Array).EnumerateArray())
        {
            var name = Text(group, "title");
            if (name.Length == 0) name = "连载章节";
            var items = Required(group, "data", JsonValueKind.Array).EnumerateArray().Reverse()
                .OrderBy(c => Number(c, "chapter_order", int.MaxValue));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var id = Text(item, "chapter_id");
                if (id.Length == 0) throw new InvalidDataException("再漫画返回了无效章节。");
                if (seen.Add(id)) chapters.Add(new(id, Text(item, "chapter_title"), name));
            }
        }
        return chapters;
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var wrapper = await QueryAsync(Settings, $"comic/chapter/{Escape(comicId)}/{Escape(chapterId)}", cancellationToken).ConfigureAwait(false);
        var chapter = Required(wrapper, "data", JsonValueKind.Object);
        if (chapter.TryGetProperty("canRead", out var canRead) && canRead.ValueKind == JsonValueKind.False)
            throw new InvalidDataException("再漫画：当前账号或游客没有本章阅读权限。请在“源设置”填写登录令牌，并在原站确认账号等级或购买权限。");
        var urls = Required(chapter, "page_url", JsonValueKind.Array);
        var pages = urls.EnumerateArray().Select((p, i) => Page(i.ToString(), p.GetString() ?? "", Website)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("再漫画：本章暂时没有可读取的图片。");
        return pages;
    }
}
