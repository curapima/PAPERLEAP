using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public sealed class GodaSource : WebSource
{
    private const string DefaultApiBase = "https://v2.apikk.top/api/v2/";
    private const string DefaultImageHost = "https://c-nd3-1.6wm.top";
    private const string StdAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    private const string CustomAlphabet = "_-9876543210abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private static readonly int[] DecodeTable = BuildDecodeTable();
    private readonly string _apiBase;

    public override string Id => "godamh";
    public override string Name => "GoDa 漫画";
    public override Uri Website => new("https://godamh.com/");
    public GodaSource() : this(null, null) { }
    public GodaSource(HttpClient? client) : this(client, null) { }
    public GodaSource(HttpClient? client, string? apiBase) : base("https://godamh.com/", client)
    {
        _apiBase = string.IsNullOrWhiteSpace(apiBase) ? DefaultApiBase : apiBase.TrimEnd('/') + "/";
    }

    protected override bool AllowRedirect(Uri from, Uri to) => base.AllowRedirect(from, to) ||
        to.Scheme == "https" && new[] { "godamh.com", "g-mh.org", "baozimh.org" }
            .Any(domain => to.Host == domain || to.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public override Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var settings = Settings;
        return SliceAsync(offset, limit, async page =>
        {
            var path = string.IsNullOrWhiteSpace(keyword)
                ? (page == 1 ? "manga" : $"manga/page/{page}")
                : $"s/{Escape(keyword.Trim())}?page={page}";
            using var doc = Html(await FetchAsync(settings, path, cancellationToken).ConfigureAwait(false));
            var comics = doc.QuerySelectorAll("div.pb-2").Select(card =>
            {
                var link = card.QuerySelector("a[href*='/manga/']");
                if (link is null) return null;
                var href = Attr(link, "href");
                if (href.Length == 0) return null;
                var title = Clean(card.QuerySelector("h3")?.TextContent);
                if (title.Length == 0) title = Clean(Attr(link, "title"));
                if (title.Length == 0) title = Clean(link.TextContent);
                return title.Length == 0 ? null : new OnlineComic(Relative(settings.ApiBaseUrl, href), title, Cover(card, settings.ApiBaseUrl));
            }).OfType<OnlineComic>().DistinctBy(c => c.Id).ToArray();
            if (comics.Length == 0 && string.IsNullOrWhiteSpace(keyword) && page == 1)
                throw new InvalidDataException("GoDa 漫画：书目页面结构已变化或当前线路不可用。");
            var hasMore = doc.QuerySelector($"a[href*='/page/{page + 1}'], a[href*='page={page + 1}']") is not null
                || doc.QuerySelectorAll("a[href]").Any(a => Clean(a.TextContent) is "下一页" or "下一頁" or "Next" or ">");
            return new ComicSearchResult(comics, hasMore);
        }, cancellationToken);
    }

    public override async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var doc = Html(await FetchAsync(settings, Relative(settings.ApiBaseUrl, comicId), cancellationToken).ConfigureAwait(false));
        var mid = Attr(doc.QuerySelector("#mangachapters"), "data-mid");
        if (mid.Length == 0)
            throw new InvalidDataException("GoDa 漫画：未能读取作品编号，请在原站确认作品状态。");
        var root = await JsonAsync(settings, $"{_apiBase}manga/get?mid={Escape(mid)}&mode=all", cancellationToken).ConfigureAwait(false);
        var data = Required(root, "data");
        var list = Required(data, "chapters");
        return Chapters(list.EnumerateArray().Select(c =>
        {
            var id = Text(c, "id");
            var title = c.TryGetProperty("attributes", out var attrs) ? Clean(Text(attrs, "title")) : "";
            return id.Length == 0 ? null : new OnlineChapter($"{mid}@{id}", title.Length > 0 ? title : id, "章节");
        }).OfType<OnlineChapter>());
    }

    public override async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var parts = chapterId.Split('@', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new InvalidDataException("GoDa 漫画：无效章节标识。");
        var root = await JsonAsync(Settings, $"{_apiBase}chapter/getinfo?m={Escape(parts[0])}&c={Escape(parts[1])}", cancellationToken).ConfigureAwait(false);
        var info = Required(Required(root, "data"), "info");
        var raw = Required(Required(info, "images"), "images");
        var urls = new List<string>();
        if (raw.ValueKind == JsonValueKind.String)
        {
            using var decoded = JsonDocument.Parse(DecodeChapterImages(raw.GetString() ?? ""));
            if (decoded.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("GoDa 漫画：章节图片数据格式异常。");
            foreach (var item in decoded.RootElement.EnumerateArray())
            {
                var u = Text(item, "url");
                if (u.Length > 0) urls.Add(Absolute(DefaultImageHost, u));
            }
        }
        else if (raw.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in raw.EnumerateArray())
            {
                var u = Text(item, "url");
                if (u.Length > 0) urls.Add(Absolute(DefaultImageHost, u));
            }
        }
        else
        {
            throw new InvalidDataException("GoDa 漫画：未知的章节图片数据格式。");
        }
        return Pages(urls, Website);
    }

    public static string DecodeChapterImages(string input)
    {
        const string prefix = "J7r";
        const string marker1 = "kD";
        const string marker2 = "W4s";
        const string suffix = "nQ";
        const int groupSize = 7;

        if (!input.StartsWith(prefix, StringComparison.Ordinal) || !input.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidDataException("GoDa 漫画：章节图片编码格式已变化。");
        var body = input.AsSpan(prefix.Length, input.Length - prefix.Length - suffix.Length);
        var payloadLen = body.Length - marker1.Length - marker2.Length;
        if (payloadLen <= 0)
            throw new InvalidDataException("GoDa 漫画：章节图片编码数据为空。");

        var aLen = payloadLen / 3;
        var bLen = (payloadLen - aLen) / 2;
        var cLen = payloadLen - aLen - bLen;

        var part1 = body[..bLen];
        var m1 = body.Slice(bLen, marker1.Length);
        var part2 = body.Slice(bLen + marker1.Length, cLen);
        var m2 = body.Slice(bLen + marker1.Length + cLen, marker2.Length);
        var part3 = body[(bLen + marker1.Length + cLen + marker2.Length)..];

        if (!m1.SequenceEqual(marker1) || !m2.SequenceEqual(marker2) || part3.Length != aLen)
            throw new InvalidDataException("GoDa 漫画：章节图片编码校验失败。");

        var reordered = string.Concat(part3, part1, part2);
        var mapped = new char[reordered.Length];
        for (var i = 0; i < reordered.Length; i += groupSize)
        {
            var len = Math.Min(groupSize, reordered.Length - i);
            var reverse = ((i / groupSize) & 1) == 1;
            for (var j = 0; j < len; j++)
            {
                var ch = reordered[reverse ? i + len - 1 - j : i + j];
                var std = ch < DecodeTable.Length ? DecodeTable[ch] : -1;
                if (std < 0) throw new InvalidDataException("GoDa 漫画：章节图片数据包含无效字符。");
                mapped[i + j] = (char)std;
            }
        }

        var base64 = new string(mapped).Replace('-', '+').Replace('_', '/');
        var pad = (4 - base64.Length % 4) % 4;
        if (pad > 0) base64 += new string('=', pad);
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException e)
        {
            throw new InvalidDataException("GoDa 漫画：章节图片数据解码失败。", e);
        }
    }

    private static int[] BuildDecodeTable()
    {
        var table = new int[128];
        Array.Fill(table, -1);
        for (var i = 0; i < CustomAlphabet.Length; i++)
            table[CustomAlphabet[i]] = StdAlphabet[i];
        return table;
    }
}
