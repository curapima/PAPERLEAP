using System.Text.Json;
using PAPERLEAP.Online;

// Run in a separate process. The old catalog shares the host's contract
// assembly and resolves the plugin's private managed and native libraries.
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var output = Console.OpenStandardOutput();
Console.SetOut(Console.Error);
var inspect = args is ["--inspect"];
byte[] payload;
try
{
    if (!inspect && args.Length != 0) return 2;
    using var catalog = new SourceCatalog([], Path.Combine(AppContext.BaseDirectory, "legacy"));
    if (catalog.Errors.Count != 0 || catalog.Sources.Count == 0)
        throw new InvalidDataException();
    object result;
    if (inspect)
    {
        result = catalog.Sources.Select(s => new { version = 1, s.Id, s.Name, s.Website, metered = false });
    }
    else
    {
        var id = Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Split('.')[0];
        var source = catalog.Sources.Single(s => s.Id == id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(27));
        var token = timeout.Token;
        using var input = Console.OpenStandardInput();
        var buffer = new byte[65537];
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (count == buffer.Length) throw new InvalidDataException();
        var req = JsonSerializer.Deserialize<Request>(buffer.AsSpan(0, count), json);
        result = req switch
        {
            { Version: 1, Action: "search", Offset: >= 0, Limit: >= 1 and <= 50 } =>
                await source.SearchAsync(req.Keyword ?? "", req.Offset, req.Limit, token),
            { Version: 1, Action: "chapters", ComicId.Length: > 0 } =>
                new { chapters = await source.GetChaptersAsync(req.ComicId, token) },
            { Version: 1, Action: "pages", ComicId.Length: > 0, ChapterId.Length: > 0 } =>
                new { pages = (await source.GetPagesAsync(req.ComicId, req.ChapterId, token)).Select(MapPage) },
            _ => new { error = "无效的漫画源请求" }
        };
    }
    payload = JsonSerializer.SerializeToUtf8Bytes(result, json);
    if (payload.Length > 8 * 1024 * 1024) throw new InvalidDataException();
}
catch (Exception ex)
{
    // Never expose a signed URL or credentials from a third-party exception.
    Console.Error.WriteLine(ex.GetType().Name);
    if (inspect) return 1;
    payload = JsonSerializer.SerializeToUtf8Bytes(new { error = "旧版图源调用失败或返回了不支持的数据" });
}
await output.WriteAsync(payload);
return 0;

static object MapPage(OnlinePage page)
{
    if (page.Encryption is not null || page.Headers?.Keys.Any(key =>
        key.ToLowerInvariant() is not ("user-agent" or "referer" or "origin" or "accept")) == true)
        throw new InvalidDataException();
    return new { page.Id, page.Url, page.Width, page.Height, page.Headers };
}

internal sealed record Request(int Version, string Action, string? Keyword, int Offset, int Limit,
    string? ComicId, string? ChapterId);
