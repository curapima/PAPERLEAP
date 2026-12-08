using System.Globalization;
using System.Text.Json;

namespace PAPERLEAP.Online;

public abstract class JsonComicSource : IConfigurableComicSource
{
    private readonly HttpClient _client;
    private SourceConnectionSettings _settings;
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract Uri Website { get; }
    public abstract string AuthorizationScheme { get; }
    public SourceConnectionSettings DefaultSettings { get; }
    public SourceConnectionSettings Settings => Volatile.Read(ref _settings);

    protected JsonComicSource(string apiBaseUrl, HttpClient? client = null)
    {
        DefaultSettings = new SourceConnectionSettings(apiBaseUrl).Validate();
        _settings = DefaultSettings;
        _client = client ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
                                     | System.Net.DecompressionMethods.Deflate
                                     | System.Net.DecompressionMethods.Brotli,
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        _client.Timeout = TimeSpan.FromSeconds(25);
        _client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
    }

    public void Configure(SourceConnectionSettings settings)
    {
        settings = settings.Validate();
        if (settings.Authorization.Length != 0 &&
            !settings.Authorization.StartsWith(AuthorizationScheme + " ", StringComparison.OrdinalIgnoreCase))
            settings = settings with { Authorization = AuthorizationScheme + " " + settings.Authorization };
        Volatile.Write(ref _settings, settings);
    }

    protected async Task<JsonElement> GetJsonAsync(SourceConnectionSettings settings, string path,
        CancellationToken token, IReadOnlyDictionary<string, string>? headers = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(settings.ApiBaseUrl), path));
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
            if (settings.Authorization.Length != 0)
                request.Headers.TryAddWithoutValidation("Authorization", settings.Authorization);
            foreach (var header in headers ?? new Dictionary<string, string>())
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 401 or 403)
                throw new InvalidDataException($"{Name}：访问受限，请在“源设置”中检查登录令牌或在原站确认阅读权限。");
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new InvalidDataException($"{Name}：接口地址已跳转，请在“源设置”中更新接口地址。");
            OnlineImageCache.ThrowForStatus(response);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            return json.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new HttpRequestException($"连接{Name}超时，请重试或检查源设置。"); }
        catch (JsonException exception)
        { throw new InvalidDataException($"{Name}返回格式异常，请检查接口地址或稍后重试。", exception); }
    }

    protected static JsonElement Required(JsonElement parent, string name, JsonValueKind kind)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw new InvalidDataException("漫画源返回的数据不完整，请更新源或稍后重试。");
        return value;
    }
    protected static string Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value.ToString() : "";
    protected static int Number(JsonElement parent, string name, int fallback = 0) =>
        int.TryParse(Text(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
    protected static string Escape(string value) => Uri.EscapeDataString(value);
    protected static OnlinePage Page(string id, string url, Uri referer)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("漫画源返回了无效图片地址。");
        // API credentials never travel to an image CDN.
        return new(id, uri, 0, 0, new Dictionary<string, string> { ["Referer"] = referer.AbsoluteUri });
    }
    public abstract Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken);
    public void Dispose() => _client.Dispose();
}
