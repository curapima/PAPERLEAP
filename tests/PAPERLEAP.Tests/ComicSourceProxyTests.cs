using System.Net;
using System.Net.Http;
using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class ComicSourceProxyTests
{
    [Theory]
    [InlineData("https://komiic.cc/api/query")]
    [InlineData("https://komiic.cc/api/image/page")]
    [InlineData("https://komiic.cc/api/login")]
    public void MainlandRequestsBypassSystemProxy(string address)
    {
        var proxy = new ComicSourceProxy(new WebProxy("http://127.0.0.1:7890"));
        var uri = new Uri(address);
        Assert.True(proxy.IsBypassed(uri));
        Assert.Equal(uri, proxy.GetProxy(uri));
    }

    [Theory]
    [InlineData("https://komiic.com/api/query")]
    [InlineData("https://komiic.com/api/image/page")]
    [InlineData("https://komiic.cc.other.test/image")]
    [InlineData("https://cdn.other.test/image")]
    public void OtherHostsKeepSystemProxy(string address)
    {
        var system = new WebProxy("http://127.0.0.1:7890");
        var proxy = new ComicSourceProxy(system);
        var uri = new Uri(address);
        Assert.Equal(system.IsBypassed(uri), proxy.IsBypassed(uri));
        Assert.Equal(system.GetProxy(uri), proxy.GetProxy(uri));
    }

    [Fact]
    public void SecureConnectionErrorIsDistinguishedFromQuota()
    {
        var exception = new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS failed");
        Assert.Contains("安全连接", OnlineImageCache.DescribeError(exception));
        Assert.DoesNotContain("额度", OnlineImageCache.DescribeError(exception));
    }
}
