using Paperleap.Mobile;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.Web;
using PAPERLEAP.Sources.Zaimanhua;

namespace PAPERLEAP.Tests;

public sealed class AndroidAccountSettingsTests
{
    [Fact]
    public void KomiicLogin_IsBoundToTheSelectedRegion()
    {
        using var china = new KomiicChinaSource();
        using var international = new KomiicSource();
        Assert.True(AccountSettings.SupportsLogin(china));
        Assert.True(AccountSettings.SupportsLogin(international));
        var prepared = AccountSettings.Prepare(china, china.Website.AbsoluteUri, "komiic-access-token=mock.a-b_c");
        Assert.Equal("mock.a-b_c", prepared.Authorization);
        Assert.Equal(china.DefaultSettings, china.Settings);
        Assert.Throws<ArgumentException>(() => AccountSettings.Prepare(international,
            prepared.ApiBaseUrl, prepared.Authorization));
        Assert.Throws<ArgumentException>(() => AccountSettings.Prepare(china, china.Website + "other/", ""));
        china.Configure(prepared);
        Assert.Equal(prepared, AccountSettings.Prepare(china, china.Website.AbsoluteUri, ""));
        Assert.Equal(china.DefaultSettings, AccountSettings.Logout(china));
        Assert.Equal(international.DefaultSettings, international.Settings);
    }

    [Theory]
    [InlineData("komiic-access-token=")]
    [InlineData("mock; another=value")]
    [InlineData("Cookie: mock")]
    [InlineData("mock\r\nHeader: value")]
    public void KomiicLogin_RejectsEmptyCookiesAndOtherHeaders(string value)
    {
        using var source = new KomiicSource();
        Assert.Throws<ArgumentException>(() => AccountSettings.Prepare(source, source.Website.AbsoluteUri, value));
    }

    [Fact]
    public void TokenSources_UseTheirOwnSchemeExactlyOnce()
    {
        using var copy = new CopyMangaSource();
        using var zai = new ZaimanhuaSource();
        using var ccc = new CreativeComicSource();
        foreach (IConfigurableComicSource source in new IConfigurableComicSource[] { copy, zai, ccc })
        {
            Assert.False(AccountSettings.SupportsLogin(source));
            var endpoint = source.DefaultSettings.ApiBaseUrl;
            var expected = source == copy ? "Token mock-value" : "Bearer mock-value";
            var prepared = AccountSettings.Prepare(source, endpoint, " mock-value ");
            Assert.Equal(expected, prepared.Authorization);
            Assert.Equal(prepared, AccountSettings.Prepare(source, endpoint, expected.ToLowerInvariant()));
            source.Configure(prepared);
            Assert.Equal(prepared, source.Settings);
        }
    }

    [Fact]
    public void BlankToken_RetainsSavedValueOnlyForUnchangedEndpoint()
    {
        using var source = new CopyMangaSource();
        source.Configure(new("https://reader.test/api/v3/", "Token saved-example"));
        var original = source.Settings;
        Assert.Equal(original, AccountSettings.Prepare(source, " https://READER.test/api/v3 ", " "));
        foreach (var changed in new[] { "https://other.test/api/v3", "https://reader.test/other", "https://reader.test:8443/api/v3" })
        {
            Assert.Empty(AccountSettings.Prepare(source, changed, "").Authorization);
            Assert.Equal("Token newly-entered", AccountSettings.Prepare(source, changed, "newly-entered").Authorization);
        }
        Assert.Equal(original with { Authorization = "" }, AccountSettings.Logout(source));
        Assert.Equal(original, source.Settings);
    }

    [Theory]
    [InlineData("http://reader.test/", "")]
    [InlineData("https://user@reader.test/", "")]
    [InlineData("https://reader.test/?token=unused", "")]
    [InlineData("https://reader.test/#part", "")]
    [InlineData("https://reader.test/\n", "")]
    [InlineData("https://reader.test/", "mock\r\nX-Header: value")]
    [InlineData("https://reader.test/", "Bearer mock")]
    [InlineData("https://reader.test/", "Token ")]
    public void InvalidInput_IsRejectedBeforeChangingTheSource(string url, string token)
    {
        using var source = new CopyMangaSource();
        Assert.Throws<ArgumentException>(() => AccountSettings.Prepare(source, url, token));
        Assert.Equal(source.DefaultSettings, source.Settings);
    }

    [Fact]
    public void CacheScope_SeparatesEndpointsAndAccountsWithoutIncludingTheToken()
    {
        using var source = new CopyMangaSource();
        var guest = AccountSettings.CacheScope(source);
        Assert.Equal(source.Id, guest);
        source.Configure(AccountSettings.Prepare(source, source.Settings.ApiBaseUrl, "test-value-a"));
        var first = AccountSettings.CacheScope(source);
        Assert.DoesNotContain("test-value-a", first);
        source.Configure(AccountSettings.Prepare(source, source.Settings.ApiBaseUrl, "test-value-b"));
        var second = AccountSettings.CacheScope(source);
        source.Configure(AccountSettings.Logout(source));
        Assert.Equal(guest, AccountSettings.CacheScope(source));
        source.Configure(new("https://reader.test/"));
        Assert.Equal(4, new[] { guest, first, second, AccountSettings.CacheScope(source) }.Distinct().Count());
    }
}
