using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class CreativeComicSource : WebSource
{
    private static readonly IReadOnlyDictionary<string, string> ApiHeaders = new Dictionary<string, string> { ["device"] = "web_desktop", ["uuid"] = "null" };
    public override string Id => "creativecomic";
    public override string Name => "CCC 追漫台";
    public override Uri Website => new("https://www.creative-comic.tw/");
    public CreativeComicSource() : this(null) { }
    public CreativeComicSource(HttpClient? client) : base("https://api.creative-comic.tw/", client) { }
    private async Task<JsonElement> QueryAsync(SourceConnectionSettings settings, string path, CancellationToken token)
    {
        var root = await JsonAsync(settings, path, token, ApiHeaders).ConfigureAwait(false);
        if (Number(root, "code", -1) != 0) throw new InvalidDataException("CCC：" + Text(root, "message"));
        return Required(root, "data");
    }
    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var data = await QueryAsync(settings, $"book?page={page}&rows_per_page=24&sort_by=like_count&class=2&category=all&keyword={Escape(keyword.Trim())}", cancellationToken).ConfigureAwait(false);
            var comics = Required(data, "data").EnumerateArray().Select(c => new OnlineComic(Text(c, "id"), Text(c, "name"), Text(c, "image1"))).ToArray();
            return new ComicSearchResult(comics, page * 24 < Number(data, "total"));
        }, cancellationToken);
    }
    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(Settings, $"book/{Escape(comicId)}/chapter", cancellationToken).ConfigureAwait(false);
        return Chapters(Required(data, "chapters").EnumerateArray().Select(c => new OnlineChapter(Text(c, "id"),
            (Number(c, "is_free") == 1 || Number(c, "is_buy") == 1 || Number(c, "is_rent") == 1 || Number(c, "sales_plan") == 0 ? "" : "🔒 ") + Text(c, "name"),
            Text(c, "vol_name") is { Length: > 0 } name ? name : "章节")));
    }
    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        var data = await QueryAsync(settings, "book/chapter/" + Escape(chapterId), cancellationToken).ConfigureAwait(false);
        var chapter = Required(data, "chapter");
        var ids = Required(chapter, "proportion").EnumerateArray().Select(p => Text(p, "id")).ToArray();
        if (ids.Length is 0 or > 2000) throw new InvalidDataException("CCC：本章没有可读页面，请确认登录或购买权限。");
        var credential = settings.Authorization.Length == 0 ? "freeforccc2020reading" : settings.Authorization[(settings.Authorization.IndexOf(' ') + 1)..];
        var digest = SHA512.HashData(Encoding.UTF8.GetBytes(credential));
        var key = digest[..32];
        var iv = key[15..31];
        var pages = new List<OnlinePage>();
        foreach (var id in ids)
        {
            var image = await QueryAsync(settings, "book/chapter/image/" + Escape(id), cancellationToken).ConfigureAwait(false);
            using var aes = Aes.Create();
            aes.Key = key;
            var decrypted = Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String(Text(image, "key")), iv));
            var parts = decrypted.Split(':');
            if (parts.Length != 2) throw new InvalidDataException("CCC：图片编码格式已变化。");
            pages.Add(Page(id, $"https://storage.googleapis.com/ccc-www/fs/chapter_content/encrypt/{Escape(id)}/2", Website) with
            { Encryption = new(parts[0], parts[1]) });
            if (pages.Count < ids.Length) await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        }
        return pages;
    }
}
