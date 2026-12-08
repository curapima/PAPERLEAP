using System.Net;

namespace PAPERLEAP.Online;

/// <summary>The mainland Komiic endpoint is reached directly; other hosts retain the system proxy.</summary>
public static class ComicHttpClient
{
    public static HttpClient Create() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxConnectionsPerServer = 16,
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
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
