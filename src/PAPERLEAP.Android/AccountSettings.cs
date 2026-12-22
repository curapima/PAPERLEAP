using System.Security.Cryptography;
using System.Text;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal static class AccountSettings
{
    private const string KomiicCookie = "komiic-access-token=";

    public static bool SupportsLogin(IConfigurableComicSource source) => source is IAccountComicSource;

    public static string TokenHint(IConfigurableComicSource source) => source switch
    {
        IAccountComicSource => "可直接粘贴本站的 komiic-access-token 值",
        { Id: "creativecomic" } => "公开章节可直接阅读，账号章节可填 Bearer 令牌",
        { Id: "baozimh" or "manhuagui" or "mangabz" or "manhuaren" or "dm5" } => "公开网页通常无需令牌",
        _ => $"可填写原站令牌，{source.AuthorizationScheme} 前缀可省略"
    };

    // Editing is side-effect free. The caller persists and applies the result on Save.
    // The UI never reads a stored token into an EditText. A blank field keeps that token
    // only when it is still bound to precisely the same normalized endpoint.
    public static SourceConnectionSettings Prepare(IConfigurableComicSource source,
        string apiBaseUrl, string authorization)
    {
        if (apiBaseUrl.Any(char.IsControl) || apiBaseUrl.Contains('\\'))
            throw new ArgumentException("接口地址不能包含控制字符或反斜杠。");
        var next = new SourceConnectionSettings(apiBaseUrl, authorization).Validate();
        if (SupportsLogin(source) && next.ApiBaseUrl != source.Website.AbsoluteUri)
            throw new ArgumentException("Komiic 只支持当前地区的原站地址，请通过漫画源切换地区。");

        var current = source.Settings;
        var value = next.Authorization;
        if (value.Length == 0)
            return next.ApiBaseUrl == current.ApiBaseUrl ? current : next;

        if (SupportsLogin(source))
        {
            if (value.StartsWith(KomiicCookie, StringComparison.Ordinal)) value = value[KomiicCookie.Length..];
            if (value.Length == 0 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_'))
                throw new ArgumentException("请只填写 komiic-access-token 的值。");
            return next with { Authorization = value };
        }

        var scheme = source.AuthorizationScheme;
        if (value.StartsWith(scheme + " ", StringComparison.OrdinalIgnoreCase))
            value = value[scheme.Length..].TrimStart();
        if (value.Equals(scheme, StringComparison.OrdinalIgnoreCase) ||
            value.Any(c => c < '!' || c > '~' || c is ';' or ','))
            throw new ArgumentException($"请填写有效的 {scheme} 令牌。");
        return next with { Authorization = $"{scheme} {value}" };
    }

    public static SourceConnectionSettings Logout(IConfigurableComicSource source) =>
        source.Settings with { Authorization = "" };

    // Komiic's China catalog also returns .com CDN links. Only mirror public
    // cover paths, never signed URLs, credentials or chapter requests.
    public static IEnumerable<Uri> CoverRoutes(string sourceId, Uri uri)
    {
        if (sourceId == "komiic-cn" && uri.Scheme == "https" && uri.IsDefaultPort &&
            uri.Host == "public.komiic.com" && uri.AbsolutePath.StartsWith("/comics/", StringComparison.Ordinal) &&
            uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length == 0)
            yield return new UriBuilder(uri) { Host = "public.komiic.cc" }.Uri;
        yield return uri;
    }

    // Some sources issue identical CDN URLs and headers to different accounts.
    // Snapshot this key when opening a chapter so later settings never relabel old requests.
    public static string CacheScope(IComicSource source)
    {
        if (source is not IConfigurableComicSource configurable) return source.Id;
        var settings = configurable.Settings;
        if (settings == configurable.DefaultSettings) return source.Id;
        var bytes = Encoding.UTF8.GetBytes(settings.ApiBaseUrl + "\n" + settings.Authorization);
        try { return source.Id + ":" + Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
