namespace PAPERLEAP.Online;

public sealed record SourceConnectionSettings(string ApiBaseUrl, string Authorization = "")
{
    public SourceConnectionSettings Validate()
    {
        if (!Uri.TryCreate(ApiBaseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("接口地址必须是 HTTPS 地址，不能包含账号、查询参数或锚点。");
        if (Authorization.Any(char.IsControl)) throw new ArgumentException("登录令牌不能包含换行或控制字符。");
        return this with { ApiBaseUrl = uri.AbsoluteUri.TrimEnd('/') + "/", Authorization = Authorization.Trim() };
    }
}

/// <summary>Optional contract; existing version 1 source plugins remain compatible.</summary>
public interface IConfigurableComicSource : IComicSource
{
    SourceConnectionSettings DefaultSettings { get; }
    SourceConnectionSettings Settings { get; }
    string AuthorizationScheme { get; }
    void Configure(SourceConnectionSettings settings);
}
