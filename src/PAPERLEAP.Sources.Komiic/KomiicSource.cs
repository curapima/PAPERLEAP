using System.Net.Http.Json;
using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Komiic;

public class KomiicSource : IComicSource
{
    private readonly HttpClient _client;
    public string Id { get; }
    public string Name { get; }
    public Uri Website { get; }
    public KomiicSource() : this(new HttpClient()) { }
    public KomiicSource(HttpClient client)
        : this(client, "komiic", "Komiic", new Uri("https://komiic.com/")) { }

    protected KomiicSource(HttpClient client, string id, string name, Uri website)
    {
        Id = id;
        Name = name;
        Website = website;
        _client = client;
        _client.BaseAddress = Website;
        _client.Timeout = TimeSpan.FromSeconds(20);
        _client.DefaultRequestHeaders.Referrer = Website;
    }

    public async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        if (string.IsNullOrWhiteSpace(keyword))
        {
            using var result = await QueryAsync("hotComics",
                "query hotComics($pagination: Pagination!) { hotComics(pagination: $pagination) { id title imageUrl } }",
                new { pagination = new { offset, limit, orderBy = "MONTH_VIEWS", asc = false } }, cancellationToken).ConfigureAwait(false);
            var comics = ReadComics(result.RootElement.GetProperty("data").GetProperty("hotComics"));
            return new(comics, comics.Length == limit);
        }
        using var search = await QueryAsync("searchComicAndAuthorQuery",
            "query searchComicAndAuthorQuery($keyword: String!) { searchComicsAndAuthors(keyword: $keyword) { comics { id title imageUrl } } }",
            new { keyword = keyword.Trim() }, cancellationToken).ConfigureAwait(false);
        var matches = ReadComics(search.RootElement.GetProperty("data").GetProperty("searchComicsAndAuthors").GetProperty("comics"));
        return new(matches.Skip(offset).Take(limit).ToArray(), matches.Length > offset + limit);
    }

    public async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        using var result = await QueryAsync("chapterByComicId",
            "query chapterByComicId($comicId: ID!) { chaptersByComicId(comicId: $comicId) { id serial type } }",
            new { comicId }, cancellationToken).ConfigureAwait(false);
        return result.RootElement.GetProperty("data").GetProperty("chaptersByComicId").EnumerateArray()
            .Select(c => new { Id = Text(c, "id"), Serial = Text(c, "serial"), Type = Text(c, "type") })
            .OrderBy(c => c.Type == "chapter" ? 0 : 1)
            .ThenBy(c => decimal.TryParse(c.Serial, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var serial) ? serial : decimal.MaxValue)
            .ThenBy(c => c.Serial, StringComparer.Ordinal)
            .Select(c => new OnlineChapter(c.Id, $"第 {c.Serial} {(c.Type == "book" ? "卷" : "话")}", c.Type)).ToArray();
    }

    public async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        using var result = await QueryAsync("imagesByChapterId",
            "query imagesByChapterId($chapterId: ID!) { imagesByChapterId(chapterId: $chapterId) { id kid width height } }",
            new { chapterId }, cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = $"{Website}comic/{Uri.EscapeDataString(comicId)}/chapter/{Uri.EscapeDataString(chapterId)}"
        };
        var pages = result.RootElement.GetProperty("data").GetProperty("imagesByChapterId").EnumerateArray()
            .Select(p => new OnlinePage(Text(p, "id"), new Uri(Website, "api/image/" + Uri.EscapeDataString(Text(p, "kid"))),
                p.GetProperty("width").GetInt32(), p.GetProperty("height").GetInt32(), headers)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("这个章节暂时没有可读取的页面。");
        return pages;
    }

    private async Task<JsonDocument> QueryAsync(string operationName, string query, object variables, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await QueryOnceAsync(operationName, query, variables, cancellationToken).ConfigureAwait(false); }
            catch (HttpRequestException exception) when (attempt < 2 &&
                (exception.StatusCode is null || (int)exception.StatusCode >= 500))
            { await Task.Delay(500 * (attempt + 1), cancellationToken).ConfigureAwait(false); }
        }
    }

    private async Task<JsonDocument> QueryOnceAsync(string operationName, string query, object variables, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync("api/query", new { operationName, query, variables }, cancellationToken)
                .ConfigureAwait(false);
            OnlineImageCache.ThrowForStatus(response);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            {
                var message = string.Join("；", errors.EnumerateArray().Select(e => Text(e, "message")));
                json.Dispose();
                throw new InvalidDataException("Komiic：" + message);
            }
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                json.Dispose();
                throw new InvalidDataException("Komiic 未返回有效数据。");
            }
            return json;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new HttpRequestException("连接 Komiic 超时，请重试。"); }
        catch (JsonException exception)
        { throw new InvalidDataException("Komiic 返回格式异常，请稍后重试。", exception); }
    }

    private static OnlineComic[] ReadComics(JsonElement array) => array.ValueKind == JsonValueKind.Null ? [] :
        array.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => new OnlineComic(Text(c, "id"), Text(c, "title"), Text(c, "imageUrl"))).ToArray();
    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : "";
    public void Dispose() => _client.Dispose();
}
