using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidReleaseTests : IDisposable
{
    private static readonly byte[] Apk = new byte[150000];
    private static readonly string Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Apk)).ToLowerInvariant();
    private static readonly AndroidRelease Release = new(new Version(1, 2, 3), Apk.Length, "v1.2.3", Digest, "");
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string PathToApk => Path.Combine(_folder.FullName, "PAPERLEAP.apk");

    public void Dispose() => _folder.Delete(true);

    [Fact]
    public async Task Check_OnlyOffersNewerStableAndroidBuilds()
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
                [
                  {"tag_name":"v2.0.0.1","draft":false,"prerelease":false,"assets":[{"name":"PAPERLEAP.apk","state":"uploaded","size":10}]},
                  {"tag_name":"v2.0.0","draft":false,"prerelease":false,"assets":[{"name":"PAPERLEAP.apk","state":"uploaded","size":999999999}]},
                  {"tag_name":"v1.2.3","draft":false,"prerelease":false,"body":"  Notes  ","assets":[
                    {"name":"PAPERLEAP.apk","state":"uploaded","size":{{Apk.Length}},"digest":"{{Digest}}"}]}
                ]
                """)
        }));
        Assert.Null(await AndroidRelease.CheckAsync(client, Release.Version, default));
        Assert.Equal(Release with { Notes = "Notes" }, await AndroidRelease.CheckAsync(client, new Version(1, 2, 2), default));
    }

    [Fact]
    public async Task Check_ApiLimitUsesOnlyTheApkDigestFromTheLatestReleasePage()
    {
        using var client = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath switch
        {
            "/repos/curapima/PAPERLEAP/releases" => new(HttpStatusCode.Forbidden),
            "/curapima/PAPERLEAP/releases/latest" => Redirect(AndroidRelease.Releases + "/tag/v1.2.3"),
            "/curapima/PAPERLEAP/releases/expanded_assets/v1.2.3" => new(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <clipboard-copy aria-label="Copy to clipboard digest for PAPERLEAP.exe" value="other"></clipboard-copy>
                    <clipboard-copy aria-label="Copy to clipboard digest for PAPERLEAP.apk" value="{Digest}"></clipboard-copy>
                    """)
            },
            "/curapima/PAPERLEAP/releases/download/v1.2.3/PAPERLEAP.apk" when request.Method == HttpMethod.Head =>
                new(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) },
            _ => throw new InvalidOperationException()
        }));
        Assert.Equal(Release, await AndroidRelease.CheckAsync(client, new Version(1, 2, 2), default));
    }

    [Fact]
    public async Task Download_ReportsProgressAndPublishesOnlyAfterVerification()
    {
        var progress = new Recorder();
        using var client = new HttpClient(new Handler(request => request.RequestUri!.Host switch
        {
            "github.com" => Redirect("https://release-assets.githubusercontent.com/content"),
            "release-assets.githubusercontent.com" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) },
            _ => throw new InvalidOperationException()
        }));
        bool verified = false;
        await Release.DownloadAsync(client, PathToApk, progress, path =>
        {
            Assert.False(File.Exists(PathToApk));
            Assert.Equal(Apk, File.ReadAllBytes(path));
            verified = true;
        }, default);
        Assert.True(verified);
        Assert.Equal(Apk, File.ReadAllBytes(PathToApk));
        Assert.True(await Release.MatchesAsync(PathToApk, default));
        Assert.False(await (Release with { Digest = "sha256:" + new string('0', 64) }).MatchesAsync(PathToApk, default));
        Assert.Equal(100, progress.Values.Last());
        Assert.Contains(progress.Values, value => value is > 0 and < 100);
        Assert.Single(_folder.GetFiles());
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com.evil.test/a")]
    [InlineData("https://user@objects.githubusercontent.com/a")]
    [InlineData("http://objects.githubusercontent.com/a")]
    [InlineData("https://objects.githubusercontent.com:8443/a")]
    [InlineData("/other")]
    public async Task Download_RejectsUntrustedRedirects(string location)
    {
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal(Release.Download, request.RequestUri!.AbsoluteUri);
            return Redirect(location);
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Release.DownloadAsync(client, PathToApk, new Recorder(), _ => Assert.Fail(), default));
        Assert.Empty(_folder.GetFiles());
    }

    [Theory]
    [InlineData("size")]
    [InlineData("hash")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("signature")]
    public async Task Download_InvalidPackageCannotReplaceAnExistingFile(string fault)
    {
        var release = fault switch
        {
            "size" => Release with { Bytes = Apk.Length - 1 },
            "hash" => Release with { Digest = "sha256:" + new string('0', 64) },
            "missing" => Release with { Digest = null },
            "malformed" => Release with { Digest = "sha256:" + new string('x', 64) },
            _ => Release
        };
        File.WriteAllText(PathToApk, "existing");
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            release.DownloadAsync(client, PathToApk, new Recorder(), _ =>
            {
                Assert.Equal("signature", fault);
                throw new InvalidDataException();
            }, default));
        Assert.Equal("existing", File.ReadAllText(PathToApk));
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public async Task Download_CancellationRemovesPartialFile()
    {
        using var cancel = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Apk) }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Release.DownloadAsync(client, PathToApk, new Recorder(cancel.Cancel), _ => Assert.Fail(), cancel.Token));
        Assert.Empty(_folder.GetFiles());
    }

    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) }
    };

    private sealed class Recorder(Action? report = null) : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value)
        {
            Values.Add(value);
            report?.Invoke();
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(send(request));
    }
}
