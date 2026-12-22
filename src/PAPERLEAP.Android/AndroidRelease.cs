using System.IO;
using System.Net.Http;
using System.Text.Json;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal sealed record AndroidRelease(Version Version, long Bytes, string Tag)
{
    public const string Releases = "https://github.com/curapima/PAPERLEAP/releases";
    public string Download => $"{Releases}/download/{Tag}/PAPERLEAP.apk";

    public static async Task<AndroidRelease?> CheckAsync(CancellationToken token)
    {
        using var client = ComicHttpClient.Create();
        client.Timeout = TimeSpan.FromSeconds(18);
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PAPERLEAP-Android/1");
        var data = await client.GetStringAsync("https://api.github.com/repos/curapima/PAPERLEAP/releases?per_page=30", token)
            .ConfigureAwait(false);
        return Parse(data);
    }

    public static AndroidRelease? Parse(string data)
    {
        using var doc = JsonDocument.Parse(data);
        AndroidRelease? latest = null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            if (release.GetProperty("tag_name").GetString() is not { Length: > 0 } tag) continue;
            string number = tag.StartsWith('v') ? tag[1..] : tag;
            if (!Version.TryParse(number, out var version) || version.Build < 0 || version.ToString() != number ||
                latest?.Version >= version) continue;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != "PAPERLEAP.apk" ||
                    asset.GetProperty("state").GetString() != "uploaded" ||
                    !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0) continue;
                // Never follow a URL supplied in release text or asset metadata.
                latest = new AndroidRelease(version, size, tag);
                break;
            }
        }
        return latest;
    }
}
