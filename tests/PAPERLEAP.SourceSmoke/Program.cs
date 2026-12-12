using System.Text.Json;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.Web;
using PAPERLEAP.Sources.Zaimanhua;

// Explicitly opt-in, real network requests. Never part of the deterministic test suite.
var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/source-qa"));
Directory.CreateDirectory(output);
var results = new List<object>();
var failed = false;
IComicSource[] allSources = [new KomiicChinaSource(), new KomiicSource(), new CopyMangaSource(), new ZaimanhuaSource(), .. WebSources.Create()];
foreach (var source in allSources)
{
    using (source)
    {
        if (args.Length > 0 && !args.Contains(source.Id)) continue;
        var stage = "browse";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var token = timeout.Token;
            var browse = await source.SearchAsync("", 0, 2, token);
            var comic = browse.Comics.First();
            Console.WriteLine($"{source.Id} browse: {comic.Title} [{comic.Id}]");
            stage = "search";
            var search = await source.SearchAsync(comic.Title, 0, 2, token);
            Console.WriteLine($"{source.Id} search: {search.Comics.Count}");
            if (search.Comics.Count == 0) throw new InvalidDataException("Search returned no matches for a listed title.");
            stage = "chapters";
            var chapters = await source.GetChaptersAsync(comic.Id, token);
            var chapter = chapters.First(c => !c.Title.StartsWith("🔒"));
            Console.WriteLine($"{source.Id} chapters: {chapters.Count}, first {chapter.Title} [{chapter.Id}]");
            stage = "pages";
            var pages = await source.GetPagesAsync(comic.Id, chapter.Id, token);
            Console.WriteLine($"{source.Id} pages: {pages.Count}");
            stage = "image";
            using var cache = new OnlineImageCache(Path.Combine(output, "images"));
            var image = await cache.GetAsync(source.Id, pages[0], token);
            var signature = Convert.ToHexString(image.AsSpan(0, Math.Min(12, image.Length)));
            if (!(signature.StartsWith("FFD8") || signature.StartsWith("89504E47") || signature.StartsWith("52494646") || signature.StartsWith("47494638")))
                throw new InvalidDataException("Image signature not recognized: " + signature);
            await File.WriteAllBytesAsync(Path.Combine(output, source.Id + "-first-page.image"), image, token);
            Console.WriteLine($"PASS {source.Id}: {image.Length} image bytes");
            results.Add(new { source.Id, success = true, comic.Title, chapters = chapters.Count, pages = pages.Count, imageBytes = image.Length });
        }
        catch (Exception e)
        {
            failed = true;
            Console.WriteLine($"FAIL {source.Id} [{stage}]: {e.Message}");
            results.Add(new { source.Id, success = false, stage, error = e.Message });
        }
    }
}
await File.WriteAllTextAsync(Path.Combine(output, "live-" + (args.Length == 0 ? "all" : string.Join('-', args)) + ".json"),
    JsonSerializer.Serialize(new { checkedAt = DateTimeOffset.UtcNow, results }, new JsonSerializerOptions { WriteIndented = true }));
return failed ? 1 : 0;
