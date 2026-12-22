using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using AngleSharp.Html.Parser;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal sealed record AndroidRelease(Version Version, long Bytes, string Tag, string? Digest, string Notes)
{
    public const string Releases = "https://github.com/curapima/PAPERLEAP/releases";
    private const string Api = "https://api.github.com/repos/curapima/PAPERLEAP/releases?per_page=30";
    private const long MaxBytes = 512L << 20;
    public string Download => $"{Releases}/download/{Tag}/PAPERLEAP.apk";
    public bool CanDownload => Digest is { Length: 71 } && Digest.StartsWith("sha256:", StringComparison.Ordinal)
        && Digest.AsSpan(7).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    public static HttpClient CreateClient()
    {
        var client = ComicHttpClient.Create();
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PAPERLEAP-Android/1");
        return client;
    }

    public static async Task<AndroidRelease?> CheckAsync(HttpClient client, Version current, CancellationToken token)
    {
        using var response = await client.GetAsync(Api, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            return await CheckPageAsync(client, current, token);
        response.EnsureSuccessStatusCode();
        var release = Parse(await response.Content.ReadAsStringAsync(token));
        return release?.Version > current ? release : null;
    }

    private static Version? StableVersion(string tag)
    {
        string number = tag.StartsWith('v') ? tag[1..] : tag;
        return Version.TryParse(number, out var version) && version.Build >= 0 && version.Revision < 0 &&
            version.ToString() == number ? version : null;
    }

    public static AndroidRelease? Parse(string data)
    {
        using var doc = JsonDocument.Parse(data);
        AndroidRelease? latest = null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            if (release.GetProperty("tag_name").GetString() is not { } tag ||
                StableVersion(tag) is not { } version || latest?.Version >= version) continue;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != "PAPERLEAP.apk" ||
                    asset.GetProperty("state").GetString() != "uploaded" ||
                    !asset.GetProperty("size").TryGetInt64(out var size) || size is <= 0 or > MaxBytes) continue;
                string? digest = asset.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
                string notes = release.TryGetProperty("body", out var body) ? body.GetString()?.Trim() ?? "" : "";
                latest = new AndroidRelease(version, size, tag, digest, notes);
                break;
            }
        }
        return latest;
    }

    // Anonymous API quota is shared by everyone behind the same public IP.
    private static async Task<AndroidRelease?> CheckPageAsync(HttpClient client, Version current, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, Releases + "/latest");
        using var response = await client.SendAsync(request, token);
        const string prefix = Releases + "/tag/";
        if (response.StatusCode != HttpStatusCode.Found || response.Headers.Location?.OriginalString is not { } url ||
            !url.StartsWith(prefix, StringComparison.Ordinal) || StableVersion(url[prefix.Length..]) is not { } version)
            throw new HttpRequestException();
        if (version <= current) return null;
        string tag = url[prefix.Length..];
        string html = await client.GetStringAsync($"{Releases}/expanded_assets/{tag}", token);
        using var page = new HtmlParser().ParseDocument(html);
        var digest = page.QuerySelector("clipboard-copy[aria-label='Copy to clipboard digest for PAPERLEAP.apk']")
            ?.GetAttribute("value");
        if (digest == null) return null;
        var release = new AndroidRelease(version, 0, tag, digest, "");
        using var head = await release.OpenAsync(client, HttpMethod.Head, token);
        if (head.Content.Headers.ContentLength is not long bytes || bytes is <= 0 or > MaxBytes)
            throw new InvalidDataException();
        return release with { Bytes = bytes };
    }

    // The shared handler disables redirects. Only the binary may move to GitHub's asset hosts.
    private async Task<HttpResponseMessage> OpenAsync(HttpClient client, HttpMethod method, CancellationToken token)
    {
        var uri = new Uri(Download);
        for (int i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(method, uri);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.MovedPermanently)
                    || response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", UserInfo: "", IsDefaultPort: true } next
                    || next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                    throw new HttpRequestException();
                uri = next;
            }
        }
        throw new HttpRequestException();
    }

    public async Task<bool> MatchesAsync(string path, CancellationToken token)
    {
        if (!CanDownload || !File.Exists(path)) return false;
        await using var file = File.OpenRead(path);
        if (file.Length != Bytes) return false;
        var hash = await SHA256.HashDataAsync(file, token);
        return hash.AsSpan().SequenceEqual(Convert.FromHexString(Digest![7..]));
    }

    public async Task DownloadAsync(HttpClient client, string path, IProgress<int> progress,
        Action<string> verifyPackage, CancellationToken token)
    {
        if (!CanDownload || Bytes is <= 0 or > MaxBytes) throw new InvalidDataException();
        string temp = path + ".pending.apk";
        try
        {
            using var response = await OpenAsync(client, HttpMethod.Get, token);
            if (response.Content.Headers.ContentLength is long length && length != Bytes)
                throw new InvalidDataException();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int percent = 0;
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > Bytes) throw new InvalidDataException();
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    int next = (int)(total * 100 / Bytes);
                    if (next != percent)
                    {
                        percent = next;
                        progress.Report(percent);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (total != Bytes || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(Digest![7..])))
                throw new InvalidDataException();
            verifyPackage(temp);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
