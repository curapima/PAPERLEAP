using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class MangaDexSource : WebSource
{
    // MangaDex rejects browser User-Agents on api.mangadex.org with a redirect to /edge/challenge.
    private static readonly IReadOnlyDictionary<string, string> ApiHeaders = new Dictionary<string, string>
    {
        ["User-Agent"] = "PAPERLEAP/0.3 (+https://github.com/paperleap)"
    };
    public override string Id => "mangadex";
    public override string Name => "MangaDex";
    public override Uri Website => new("https://mangadex.org/");
    public MangaDexSource() : this(null) { }
    public MangaDexSource(HttpClient? client) : base("https://api.mangadex.org/", client) { }
    public override async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        var query = $"manga?limit={limit}&offset={offset}&includes[]=cover_art&contentRating[]=safe&contentRating[]=suggestive&order[followedCount]=desc";
        if (!string.IsNullOrWhiteSpace(keyword)) query += "&title=" + Escape(keyword.Trim());
        var root = await JsonAsync(Settings, query, cancellationToken, ApiHeaders).ConfigureAwait(false);
        var comics = Required(root, "data").EnumerateArray().Select(c =>
        {
            var id = Text(c, "id");
            var a = Required(c, "attributes");
            var title = Required(a, "title");
            var name = new[] { "zh", "zh-hk", "en", "ja-ro" }.Select(lang => Text(title, lang)).FirstOrDefault(t => t.Length > 0)
                ?? title.EnumerateObject().FirstOrDefault().Value.ToString();
            var cover = Required(c, "relationships").EnumerateArray().FirstOrDefault(r => Text(r, "type") == "cover_art");
            var file = cover.ValueKind == JsonValueKind.Object && cover.TryGetProperty("attributes", out var ca) ? Text(ca, "fileName") : "";
            return new OnlineComic(id, name, file.Length > 0 ? $"https://uploads.mangadex.org/covers/{id}/{file}.256.jpg" : null);
        }).ToArray();
        return new(comics, offset + comics.Length < Number(root, "total"));
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var chapters = new List<OnlineChapter>();
        for (var offset = 0; offset < 10000; offset += 500)
        {
            var root = await JsonAsync(settings, $"manga/{Escape(comicId)}/feed?limit=500&offset={offset}&includes[]=scanlation_group&order[volume]=asc&order[chapter]=asc&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic", cancellationToken, ApiHeaders).ConfigureAwait(false);
            var data = Required(root, "data").EnumerateArray().ToArray();
            foreach (var chapter in data)
            {
                var a = Required(chapter, "attributes");
                if (Number(a, "pages") == 0 || Text(a, "externalUrl").Length > 0) continue;
                var groups = Required(chapter, "relationships").EnumerateArray()
                    .Where(r => Text(r, "type") == "scanlation_group" && r.TryGetProperty("attributes", out _))
                    .Select(r => Text(Required(r, "attributes"), "name"));
                var credit = string.Join(" / ", groups);
                var language = Text(a, "translatedLanguage");
                var title = Clean($"{Text(a, "chapter")} {Text(a, "title")}");
                chapters.Add(new(Text(chapter, "id"), title.Length > 0 ? title : "未命名章节", $"{language} · {(credit.Length > 0 ? credit : "未署名")}"));
            }
            if (offset + data.Length >= Number(root, "total") || data.Length == 0) return Chapters(chapters);
        }
        throw new InvalidDataException("MangaDex：目录超过接口分页上限，请在原站按语言筛选。");
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var root = await JsonAsync(Settings, $"at-home/server/{Escape(chapterId)}", cancellationToken, ApiHeaders).ConfigureAwait(false);
        var chapter = Required(root, "chapter");
        var prefix = Text(root, "baseUrl").TrimEnd('/') + "/data/" + Text(chapter, "hash") + "/";
        return Pages(Required(chapter, "data").EnumerateArray().Select(f => prefix + f.GetString()));
    }
}
