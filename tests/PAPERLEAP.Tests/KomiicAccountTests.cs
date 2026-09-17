using System.Net;
using System.Net.Http;
using System.Text.Json;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.Komiic;

namespace PAPERLEAP.Tests;

public sealed class KomiicAccountTests
{
    [Theory]
    [InlineData(false, "komiic.com")]
    [InlineData(true, "komiic.cc")]
    public async Task LoginAppliesCookieDeletionHeadersBeforeReadingIssuedToken(bool china, string host)
    {
        var client = new HttpClient(new StubHandler((_, _) =>
        {
            var response = OnlineSourceTests.Json("{}");
            response.Headers.Add("Set-Cookie", new[]
            {
                "komiic-access-token=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT",
                $"komiic-access-token=; Domain={host}; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT",
                $"komiic-access-token=new.valid.token; Domain={host}; Path=/; Secure; HttpOnly"
            });
            return Task.FromResult(response);
        }));
        using KomiicSource source = china ? new KomiicChinaSource(client) : new KomiicSource(client);
        var settings = await source.LoginAsync("reader@example.test", "test-password", default);
        Assert.Equal("new.valid.token", settings.Authorization);
        Assert.Equal("", source.Settings.Authorization);
    }

    [Theory]
    [InlineData("komiic-access-token=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT")]
    [InlineData("komiic-access-token=other.path.token; Path=/unrelated; Secure")]
    public async Task LoginRejectsDeletedOrUnusableToken(string lastCookie)
    {
        using var source = new KomiicSource(new HttpClient(new StubHandler((_, _) =>
        {
            var response = OnlineSourceTests.Json("{}");
            response.Headers.Add("Set-Cookie", new[]
            {
                "komiic-access-token=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT", lastCookie
            });
            return Task.FromResult(response);
        })));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.LoginAsync("reader@example.test", "test-password", default));
    }

    [Fact]
    public async Task LaterDeletionDoesNotResurrectEarlierToken()
    {
        using var source = new KomiicSource(new HttpClient(new StubHandler((_, _) =>
        {
            var response = OnlineSourceTests.Json("{}");
            response.Headers.Add("Set-Cookie", new[]
            {
                "komiic-access-token=revoked.token; Path=/; Secure",
                "komiic-access-token=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT"
            });
            return Task.FromResult(response);
        })));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.LoginAsync("reader@example.test", "test-password", default));
    }

    [Fact]
    public async Task LoginReturnsCookieWithoutSavingPasswordAndQuotaAcceptsStringReset()
    {
        using var source = new KomiicSource(new HttpClient(new StubHandler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("komiic.com", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/api/login")
            {
                Assert.Equal("reader@example.test", body.RootElement.GetProperty("email").GetString());
                Assert.Equal("password-test", body.RootElement.GetProperty("password").GetString());
                var response = OnlineSourceTests.Json("{}");
                response.Headers.Add("Set-Cookie", "komiic-access-token=test.token.value; Secure; Path=/");
                return response;
            }
            Assert.Equal("komiic-access-token=test.token.value", Assert.Single(request.Headers.GetValues("Cookie")));
            Assert.False(body.RootElement.TryGetProperty("password", out _));
            return OnlineSourceTests.Json("""{"data":{"getImageLimit":{"limit":800,"usage":120,"resetInSeconds":"3600"}}}""");
        })));
        var settings = await source.LoginAsync(" reader@example.test ", "password-test", default);
        Assert.Equal("", source.Settings.Authorization);
        Assert.Equal("test.token.value", settings.Authorization);
        source.Configure(settings);
        Assert.Equal(new SourceImageQuota(800, 120, 3600), await source.GetQuotaAsync(settings, default));
    }

    [Fact]
    public async Task AccountCookieReachesImageApiAndLogoutReturnsToGuest()
    {
        var cookieSeen = false;
        using var source = new KomiicChinaSource(new HttpClient(new StubHandler((request, _) =>
        {
            cookieSeen = request.Headers.Contains("Cookie");
            return Task.FromResult(OnlineSourceTests.Json("""{"data":{"imagesByChapterId":[{"id":"1","kid":"k","width":10,"height":20}]}}"""));
        })));
        source.Configure(source.DefaultSettings with { Authorization = "komiic-access-token=account.token" });
        var pages = await source.GetPagesAsync("book", "chapter", default);
        Assert.True(cookieSeen);
        Assert.Equal("komiic.cc", pages[0].Url.Host);
        Assert.Equal("komiic-access-token=account.token", pages[0].Headers!["Cookie"]);
        source.Configure(source.DefaultSettings);
        pages = await source.GetPagesAsync("book", "chapter", default);
        Assert.False(cookieSeen);
        Assert.False(pages[0].Headers!.ContainsKey("Cookie"));
        Assert.Throws<ArgumentException>(() => source.Configure(new("https://other.test/", "account.token")));
        Assert.Throws<ArgumentException>(() => source.Configure(source.DefaultSettings with { Authorization = "token; other=secret" }));
    }

    [Fact]
    public void KomiicPaymentRequiredHasQuotaMessageButOtherHostsDoNot()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.PaymentRequired)
        { RequestMessage = new(HttpMethod.Get, "https://komiic.com/api/image/a") };
        Assert.Contains("额度", Assert.Throws<HttpRequestException>(() => OnlineImageCache.ThrowForStatus(response)).Message);
        response.RequestMessage.RequestUri = new("https://other.test/image/a");
        Assert.DoesNotContain("额度", Assert.Throws<HttpRequestException>(() => OnlineImageCache.ThrowForStatus(response)).Message);
    }
}
