using System.Net;

namespace PAPERLEAP.Online;

/// <summary>The mainland Komiic endpoint is reached directly; other hosts retain the system proxy.</summary>
public static class ComicHttpClient
{
    public static HttpClient Create() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Proxy = new ComicSourceProxy(HttpClient.DefaultProxy)
    });
}

public sealed class ComicSourceProxy(IWebProxy systemProxy) : IWebProxy
{
    private static bool UseDirectConnection(Uri destination) =>
        destination.Host.Equals("komiic.cc", StringComparison.OrdinalIgnoreCase);

    public ICredentials? Credentials { get => systemProxy.Credentials; set => systemProxy.Credentials = value; }
    public Uri? GetProxy(Uri destination) => UseDirectConnection(destination) ? destination : systemProxy.GetProxy(destination);
    public bool IsBypassed(Uri host) => UseDirectConnection(host) || systemProxy.IsBypassed(host);
}
