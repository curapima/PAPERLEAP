using System.Net;
using System.Net.Sockets;

namespace PAPERLEAP.Online;

/// <summary>The mainland Komiic endpoint is reached directly; other hosts retain the system proxy.</summary>
public static class ComicHttpClient
{
    private static readonly TimeSpan HappyEyeballsDelay = TimeSpan.FromMilliseconds(180);

    public static HttpClient Create() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxConnectionsPerServer = 24,
        EnableMultipleHttp2Connections = true,
        InitialHttp2StreamWindowSize = 1024 * 1024,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
        KeepAlivePingDelay = TimeSpan.FromSeconds(25),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(8),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = ConnectFastAsync,
        Proxy = new ComicSourceProxy(HttpClient.DefaultProxy)
    })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    public static HttpRequestMessage CreateRequest(HttpClient client, HttpMethod method, Uri uri) => new(method, uri)
    {
        Version = client.DefaultRequestVersion,
        VersionPolicy = client.DefaultVersionPolicy
    };

    public static HttpRequestMessage CreateRequest(HttpClient client, HttpMethod method, string relativeOrAbsoluteUri) =>
        new(method, relativeOrAbsoluteUri)
        {
            Version = client.DefaultRequestVersion,
            VersionPolicy = client.DefaultVersionPolicy
        };

    // RFC 8305 Happy Eyeballs: race IPv6 and IPv4 so a stalled address family on mobile
    // dual-stack networks falls back within ~180 ms instead of hanging for ConnectTimeout.
    private static async ValueTask<Stream> ConnectFastAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (IPAddress.TryParse(host, out var literal))
            return await ConnectSingleAsync(literal, port, cancellationToken).ConfigureAwait(false);

        var resolved = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (resolved.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        if (resolved.Length == 1)
            return await ConnectSingleAsync(resolved[0], port, cancellationToken).ConfigureAwait(false);

        var candidates = OrderAddresses(resolved);
        if (candidates.Count == 1)
            return await ConnectSingleAsync(candidates[0], port, cancellationToken).ConfigureAwait(false);

        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var winner = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        Socket? claimed = null;
        Exception? firstError = null;
        var pending = 0;

        async Task TryConnectAsync(IPAddress address)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(address, port, race.Token).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref claimed, socket, null) == null)
                {
                    socket = null;
                    race.Cancel();
                    winner.TrySetResult(claimed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !race.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
            }
            finally
            {
                socket?.Dispose();
                if (Interlocked.Decrement(ref pending) == 0 && Volatile.Read(ref claimed) == null)
                    winner.TrySetResult(null!);
            }
        }

        // Start one attempt immediately, then stagger alternate-family attempts every 180 ms.
        var attempts = new List<Task>(candidates.Count);
        Interlocked.Increment(ref pending);
        try
        {
            for (var i = 0; i < candidates.Count && !race.IsCancellationRequested; i++)
            {
                Interlocked.Increment(ref pending);
                var task = TryConnectAsync(candidates[i]);
                attempts.Add(task);
                if (i + 1 >= candidates.Count) break;
                var delay = Task.Delay(HappyEyeballsDelay, race.Token);
                var finished = await Task.WhenAny(winner.Task, task, delay).ConfigureAwait(false);
                if (finished == winner.Task && Volatile.Read(ref claimed) != null) break;
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref pending) == 0 && Volatile.Read(ref claimed) == null)
                winner.TrySetResult(null!);
        }

        var connected = await winner.Task.ConfigureAwait(false);
        if (connected != null)
            return new NetworkStream(connected, ownsSocket: true);

        cancellationToken.ThrowIfCancellationRequested();
        throw firstError ?? new SocketException((int)SocketError.NetworkUnreachable);
    }

    private static async ValueTask<Stream> ConnectSingleAsync(IPAddress address, int port, CancellationToken token)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static List<IPAddress> OrderAddresses(IPAddress[] addresses)
    {
        var v6 = new List<IPAddress>(addresses.Length);
        var v4 = new List<IPAddress>(addresses.Length);
        foreach (var address in addresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6) v6.Add(address);
            else if (address.AddressFamily == AddressFamily.InterNetwork) v4.Add(address);
        }

        var ordered = new List<IPAddress>(Math.Min(6, v6.Count + v4.Count));
        var first = addresses[0].AddressFamily == AddressFamily.InterNetworkV6 ? v6 : v4;
        var second = ReferenceEquals(first, v6) ? v4 : v6;
        for (var i = 0; ordered.Count < 6 && (i < first.Count || i < second.Count); i++)
        {
            if (i < first.Count) ordered.Add(first[i]);
            if (ordered.Count < 6 && i < second.Count) ordered.Add(second[i]);
        }
        return ordered;
    }
}

public sealed class ComicSourceProxy(IWebProxy systemProxy) : IWebProxy
{
    private static bool UseDirectConnection(Uri destination) =>
        destination.Host.Equals("komiic.cc", StringComparison.OrdinalIgnoreCase);

    public ICredentials? Credentials { get => systemProxy.Credentials; set => systemProxy.Credentials = value; }
    public Uri? GetProxy(Uri destination) => UseDirectConnection(destination) ? destination : systemProxy.GetProxy(destination);
    public bool IsBypassed(Uri host) => UseDirectConnection(host) || systemProxy.IsBypassed(host);
}
