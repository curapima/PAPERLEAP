using System.Net;
using System.Net.Http;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.Domain;
using PAPERLEAP.ViewModels;
using SkiaSharp;

namespace PAPERLEAP.Tests;

public sealed class OnlineImageTests
{
    [Fact]
    public Task NavigatingIntoActivePrefetch_PreservesTheDownload() => ReaderResponsivenessTests.RunOnDispatcherAsync(async () =>
    {
        using var folder = new TestFolder();
        var pngBytes = EncodeImage(60, 90, SKColors.Black, SKEncodedImageFormat.Png);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextPageDownloads = 0;
        var cancellations = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/next")
            {
                Interlocked.Increment(ref nextPageDownloads);
                entered.TrySetResult();
                try { await release.Task.WaitAsync(token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref cancellations); throw; }
            }
            return Bytes(pngBytes, "image/png");
        }));
        using var reader = new ReaderViewModel { ReaderMode = ReaderMode.SinglePage };
        await reader.OpenAsync(() => new OnlineComicDocument("test", "comic", "chapter",
            [Page("cover"), Page("next")], cache), "test");
        var settings = new PageLayoutSettings(1000, 800, FitMode.FitPage, 1, 1);
        await Render();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        reader.GoNext();
        var visible = Render();
        release.TrySetResult();
        await visible.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, nextPageDownloads);
        Assert.Equal(0, cancellations);
        Assert.NotNull(reader.VisiblePages[0].Image);

        Task<bool> Render()
        {
            var slot = reader.VisiblePages[0];
            return reader.RenderVisibleAsync(new Dictionary<PageSlotViewModel, int>
                { [slot] = settings.Calculate([slot.PageSize])[0].PixelWidth }, reader.BeginRenderPass(), settings);
        }
    });

    [Fact]
    public async Task SkippingStalledOnlinePage_CancelsHttpAndRendersLatestPage()
    {
        using var folder = new TestFolder();
        var pngBytes = EncodeImage(60, 90, SKColors.Black, SKEncodedImageFormat.Png);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/slow")
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            }
            return Bytes(pngBytes, "image/png");
        }));
        var document = new OnlineComicDocument("test", "comic", "chapter", [Page("slow"), Page("fast")], cache);
        await using var renderer = new PageRenderService(document); // just one worker, to detect head-of-line blocking
        using var cancellation = new CancellationTokenSource();
        var old = renderer.GetAsync(RenderRequest.FullPage(0, 128), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        var latest = await renderer.GetAsync(RenderRequest.FullPage(1, 128), default)
            .WaitAsync(TimeSpan.FromSeconds(2));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(128, latest.Page.Width);
        Assert.Single(Directory.GetFiles(folder.Path, "*.image"));
    }

    private static byte[] EncodeImage(int width, int height, SKColor color, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    private static OnlinePage Page(string id = "1") => new(id, new Uri("https://example.test/" + id), 60, 90,
        new Dictionary<string, string> { ["Referer"] = "https://example.test/chapter" });
    private static HttpResponseMessage Bytes(byte[] data, string type = "image/jpeg")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    [Fact]
    public async Task ConcurrentReadersDownloadOnceAndDiskCacheSurvivesNewInstance()
    {
        using var folder = new TestFolder();
        var calls = 0;
        using (var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal("https://example.test/chapter", request.Headers.Referrer!.ToString());
            await Task.Delay(30, token);
            return Bytes([1, 2, 3]);
        })))
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => cache.GetAsync("test", Page(), default)));
            Assert.All(results, bytes => Assert.Equal(new byte[] { 1, 2, 3 }, bytes));
            Assert.Equal(1, calls);
        }
        using var reopened = new OnlineImageCache(folder.Path, new StubHandler((_, _) => throw new InvalidOperationException("Network must not be used")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await reopened.GetAsync("test", Page(), default));
    }

    [Fact]
    public async Task CancelledDownloadDoesNotPoisonCacheOrBlockAnotherReader()
    {
        using var folder = new TestFolder();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return Bytes([7]);
        }));
        using var cancellation = new CancellationTokenSource();
        var first = cache.GetAsync("test", Page(), cancellation.Token);
        await entered.Task;
        var second = cache.GetAsync("test", Page(), default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(new byte[] { 7 }, await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task QuotaFailureIsNotRetriedOrCached()
    {
        using var folder = new TestFolder();
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("test", Page(), default));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(1, calls);
        Assert.Empty(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task ConcurrentDownloads_AreBoundedAndStartedAtIntervals()
    {
        using var folder = new TestFolder();
        var starts = new System.Collections.Concurrent.ConcurrentQueue<DateTimeOffset>();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (_, token) =>
        {
            starts.Enqueue(DateTimeOffset.UtcNow);
            await Task.Delay(80, token);
            return Bytes([1, 2, 3]);
        }));

        await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(index => cache.GetAsync("test", Page(index.ToString()), default)));

        var ordered = starts.Order().ToArray();
        Assert.Equal(5, ordered.Length);
        Assert.All(ordered.Zip(ordered.Skip(1)), pair =>
            Assert.True(pair.Second - pair.First >= TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task PrefetchPagesAsync_CachesEveryPageInOrder()
    {
        using var folder = new TestFolder();
        var requestedPages = new List<string>();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((request, _) =>
        {
            requestedPages.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Bytes([1, 2, 3]));
        }));
        var content = new OnlineContentStore(cache);
        var pages = Enumerable.Range(0, 3).Select(index => Page(index.ToString())).ToArray();

        await content.PrefetchPagesAsync("test", pages, default);

        Assert.Equal(new[] { "/0", "/1", "/2" }, requestedPages);
        Assert.Equal(3, Directory.GetFiles(folder.Path, "*.image").Length);
    }

    [Fact]
    public async Task HtmlResponseIsRejectedAndBudgetIsEnforced()
    {
        using var folder = new TestFolder();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/html" ? Bytes([1], "text/html") : Bytes([1, 2, 3, 4]))), budgetBytes: 6);
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.GetAsync("test", Page("html"), default));
        await cache.GetAsync("test", Page("a"), default);
        await cache.GetAsync("test", Page("b"), default);
        Assert.True(new DirectoryInfo(folder.Path).GetFiles().Sum(f => f.Length) <= 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChapterDecodesJpegAndWebPWithoutDownloadingOtherPages(bool webp)
    {
        using var folder = new TestFolder();
        var encoded = EncodeImage(60, 90, new SKColor(200, 80, 30),
            webp ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Jpeg);
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Bytes(encoded, webp ? "image/webp" : "image/jpeg"));
        }));
        using IPagedDocument document = new OnlineComicDocument("test", "comic", "chapter", [Page(), Page("2")], cache);
        Assert.Equal(2, document.PageCount);
        Assert.Equal(0, calls);
        await document.WarmPageMetadataAsync(0, default);
        Assert.Equal(0, calls);
        var rendered = await document.RenderAsync(RenderRequest.FullPage(0, 128), default);
        Assert.Equal(128, rendered.Width);
        Assert.Equal(192, rendered.Height);
        Assert.Equal(128 * 192 * 4, rendered.Pixels.Length);
        Assert.InRange(rendered.Pixels[2], (byte)190, (byte)210);
        Assert.Equal(1, calls);
        var tile = await document.RenderAsync(new RenderRequest(0, 256, new PageRegion(0.5, 0, 0.5, 1)), default);
        Assert.Equal(128, tile.Width);
        Assert.Equal(384, tile.Height);
        Assert.Equal(1, calls);
    }
}
