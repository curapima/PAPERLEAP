using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.CopyManga;

public sealed class CopyMangaSource : JsonComicSource
{
    public override string Id => "copymanga";
    public override string Name => "拷贝漫画";
    public override Uri Website => new("https://www.mangacopy.com/");
    public override string AuthorizationScheme => "Token";
    public CopyMangaSource() : this(null) { }
    public CopyMangaSource(HttpClient? client) : base("https://api.2024manga.com/api/v3/", client) { }

    private static readonly IReadOnlyDictionary<string, string> ApiHeaders = new Dictionary<string, string>
    {
        ["version"] = "2024.04.28",
        ["webp"] = "1",
        ["platform"] = "3",
        ["X-Requested-With"] = "com.manga2020.app"
    };

    private async Task<JsonElement> QueryAsync(SourceConnectionSettings settings, string path, CancellationToken token)
    {
        var root = await GetJsonAsync(settings, path, token, ApiHeaders).ConfigureAwait(false);
        if (Number(root, "code") != 200)
            throw new InvalidDataException($"拷贝漫画：请求未成功（{Text(root, "code")}），请检查源设置和原站阅读权限。");
        return Required(root, "results", JsonValueKind.Object);
    }

    public override async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        var path = string.IsNullOrWhiteSpace(keyword) ? "comics?ordering=-popular&free_type=1" : "search/comic?q=" + Escape(keyword.Trim());
        var result = await QueryAsync(Settings, $"{path}&limit={limit}&offset={offset}&platform=3", cancellationToken).ConfigureAwait(false);
        var comics = Required(result, "list", JsonValueKind.Array).EnumerateArray()
            .Select(c => new OnlineComic(Text(c, "path_word"), Text(c, "name"), Text(c, "cover"))).ToArray();
        return new(comics, comics.Length > 0 && (Number(result, "total", -1) is var total && total >= 0
            ? offset + comics.Length < total : comics.Length == limit));
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var detail = await QueryAsync(settings, $"comic2/{Escape(comicId)}?format=json&platform=3", cancellationToken).ConfigureAwait(false);
        var groups = Required(detail, "groups", JsonValueKind.Object).EnumerateObject().ToArray();
        var chapters = new List<OnlineChapter>();
        foreach (var group in groups.OrderBy(g => g.Name == "default" ? 0 : 1))
        {
            var groupId = Text(group.Value, "path_word");
            if (groupId.Length == 0) groupId = group.Name;
            var groupName = Text(group.Value, "name");
            if (groupName.Length == 0 || groupId == "default") groupName = groupId == "default" ? "连载章节" : groupId;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<(OnlineChapter Chapter, int Order)>();
            for (var offset = 0; ;)
            {
                var result = await QueryAsync(settings,
                    $"comic/{Escape(comicId)}/group/{Escape(groupId)}/chapters?limit=500&offset={offset}&_update=true&format=json&platform=3",
                    cancellationToken).ConfigureAwait(false);
                var items = Required(result, "list", JsonValueKind.Array).EnumerateArray().ToArray();
                var total = Number(result, "total", -1);
                if (items.Length == 0)
                {
                    if (total > offset) throw new InvalidDataException("拷贝漫画章节分页提前结束，请重试。");
                    break;
                }
                var before = seen.Count;
                foreach (var item in items)
                {
                    var id = Text(item, "uuid");
                    if (id.Length == 0) throw new InvalidDataException("拷贝漫画返回了无效章节。");
                    if (seen.Add(id)) entries.Add((new(id, Text(item, "name"), groupName), Number(item, "ordered", offset + entries.Count)));
                }
                if (seen.Count == before) throw new InvalidDataException("拷贝漫画重复返回同一页目录，请重试或更新源。");
                offset += items.Length;
                if (total >= 0 ? offset >= total : items.Length < Number(result, "limit", 500)) break;
            }
            chapters.AddRange(entries.OrderBy(c => c.Order).Select(c => c.Chapter));
        }
        return chapters;
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var result = await QueryAsync(Settings, $"comic/{Escape(comicId)}/chapter/{Escape(chapterId)}?format=json&platform=3", cancellationToken).ConfigureAwait(false);
        var chapter = Required(result, "chapter", JsonValueKind.Object);
        var contents = Required(chapter, "contents", JsonValueKind.Array);
        var referer = new Uri(Website, $"comic/{Escape(comicId)}/chapter/{Escape(chapterId)}");
        var pages = contents.EnumerateArray().Select((p, i) => Page(i.ToString(), Text(p, "url"), referer)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("拷贝漫画：章节没有可读取的图片，请在原站检查阅读权限。");
        return pages;
    }
}
