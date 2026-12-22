using System.Collections.Concurrent;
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
    public async Task VisibleSpread_BypassesFullPrefetchQueueWithoutDuplicateDownloads()
    {
        using var folder = new TestFolder();
        using var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<string>();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            calls.Enqueue(request.RequestUri!.AbsolutePath);
            entered.Release();
            await release.Task.WaitAsync(token);
            return Bytes([1]);
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var pages = Enumerable.Range(0, 6).Select(i => Page(i.ToString())).ToArray();
        var background = pages.Select(page =>
            cache.GetAsync("test", page, OnlineImagePriority.Prefetch, timeout.Token)).ToArray();
        for (var i = 0; i < 4; i++) await entered.WaitAsync(timeout.Token);
        Assert.Equal(4, calls.Count);

        // Neither visible page may wait behind the four stalled background requests.
        var visible = pages.Skip(4).Select(page =>
            cache.GetAsync("test", page, OnlineImagePriority.Visible, timeout.Token)).ToArray();
        await entered.WaitAsync(timeout.Token);
        await entered.WaitAsync(timeout.Token);
        release.SetResult();
        await Task.WhenAll(background.Concat(visible));
        Assert.Equal(new[] { "/0", "/1", "/2", "/3", "/4", "/5" }, calls.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MovingWindow_UsesNaturalSizesAndPreservesOverlappingTransfers(bool enhance) =>
        ReaderResponsivenessTests.RunOnDispatcherAsync(async () =>
    {
        using var folder = new TestFolder();
        var portrait = EncodeImage(60, 120, SKColors.Black, SKEncodedImageFormat.Png);
        var landscape = EncodeImage(120, 60, SKColors.Gray, SKEncodedImageFormat.Png);
        var calls = new ConcurrentQueue<int>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            var index = int.Parse(request.RequestUri!.Segments.Last());
            calls.Enqueue(index);
            if (index == 3) await release.Task.WaitAsync(token);
            return Bytes(index % 2 == 0 ? portrait : landscape, "image/png");
        }));
        using var reader = new ReaderViewModel();
        var pages = Enumerable.Range(0, 15).Select(i => Page(i.ToString()) with { Width = 0, Height = 0 }).ToArray();
        var doc = new OnlineComicDocument("test", "book", "chapter", pages, cache);
        await reader.OpenAsync(() => doc, "test");
        var settings = new PageLayoutSettings(1000, 700, FitMode.FitPage, 1, 1.25, EnhanceMonochrome: enhance);
        var renderer = (PageRenderService)typeof(ReaderViewModel).GetField("_renderer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reader)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await reader.RenderVisibleAsync(Widths(), reader.BeginRenderPass(), settings);
        // The stalled second spread cannot block a later one or cause the entire chapter to download.
        await WaitForSpread(1);
        await WaitForSpread(5);
        while (Directory.GetFiles(folder.Path, "*.image").Length < 12) await Task.Delay(5, timeout.Token);
        Assert.Equal(Enumerable.Range(0, 13), calls.Order());
        reader.GoNext();
        Assert.True(reader.TryApplyCachedVisible(Widths(), settings));
        Assert.All(reader.VisiblePages, slot => Assert.True(slot.Image?.IsFrozen));
        while (Directory.GetFiles(folder.Path, "*.image").Length < 14) await Task.Delay(5, timeout.Token);
        release.SetResult();
        await WaitForSpread(3);
        reader.GoNext();
        Assert.True(reader.TryApplyCachedVisible(Widths(), settings));
        Assert.Equal(Enumerable.Range(0, 15), calls.Order());

        Dictionary<PageSlotViewModel, int> Widths()
        {
            var sizes = settings.Calculate(reader.VisiblePages.Select(slot => slot.PageSize).ToArray());
            for (var i = 0; i < sizes.Length; i++) reader.VisiblePages[i].DisplayHeight = sizes[i].Height;
            return reader.VisiblePages.Select((slot, i) => (slot, sizes[i].PixelWidth))
                .ToDictionary(pair => pair.slot, pair => pair.PixelWidth);
        }

        async Task WaitForSpread(int first)
        {
            var sizes = settings.Calculate([new PageSize(120, 60), new PageSize(60, 120)]);
            while (!renderer.IsCached(RenderRequest.ForReader(first, sizes[0].PixelWidth,
                       sizes[0].Height, settings, RenderPriority.Immediate)) ||
                   !renderer.IsCached(RenderRequest.ForReader(first + 1, sizes[1].PixelWidth,
                       sizes[1].Height, settings, RenderPriority.Immediate)))
                await Task.Delay(5, timeout.Token);
        }
    });

    [Fact]
    public Task JumpAndSuspend_CancelOldWindowAndRespectMeteredReadingDirection() =>
        ReaderResponsivenessTests.RunOnDispatcherAsync(async () =>
    {
        using var folder = new TestFolder();
        var png = EncodeImage(60, 90, SKColors.Gray, SKEncodedImageFormat.Png);
        var started = new ConcurrentQueue<int>();
        var cancelled = new ConcurrentQueue<int>();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            var index = int.Parse(request.RequestUri!.Segments.Last());
            started.Enqueue(index);
            if (index is not (0 or 10))
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.Enqueue(index); throw; }
            }
            return Bytes(png, "image/png");
        }));
        using var reader = new ReaderViewModel { ReaderMode = ReaderMode.SinglePage };
        var pages = Enumerable.Range(0, 16).Select(i => Page(i.ToString())).ToArray();
        await reader.OpenAsync(() => new OnlineComicDocument("test", "book", "chapter", pages, cache,
            hasImageQuota: true), "test");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Render();
        while (started.Count < 3) await Task.Delay(5, timeout.Token);
        reader.GoToPage(11);
        reader.GoPrevious();
        await Render();
        while (started.Count < 7) await Task.Delay(5, timeout.Token);
        reader.SuspendOnlineReading();
        while (cancelled.Count < 5) await Task.Delay(5, timeout.Token);
        Assert.Equal(new[] { 0, 1, 2, 8, 9, 10, 11 }, started.Order());
        Assert.Equal(new[] { 1, 2, 8, 9, 11 }, cancelled.Order());

        Task<bool> Render() => reader.RenderVisibleAsync(
            new Dictionary<PageSlotViewModel, int> { [reader.VisiblePages[0]] = 256 },
            reader.BeginRenderPass(), new PageLayoutSettings(800, 600, FitMode.FitPage, 1, 1));
    });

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
    public async Task MonochromeEnhancement_IsCachedSeparatelyAndReusesOnlineBytes(bool webp)
    {
        using var folder = new TestFolder();
        using var image = new SKBitmap(256, 96, SKColorType.Gray8, SKAlphaType.Opaque);
        byte[] ink = [20, 20, 36, 90, 165, 219, 235, 235];
        for (var x = 0; x < image.Width; x++)
        {
            var gray = ink[Math.Clamp(x - 124, 0, ink.Length - 1)];
            for (var y = 0; y < image.Height; y++)
                image.SetPixel(x, y, new SKColor(gray, gray, gray));
        }

        using var encoded = image.Encode(webp ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Jpeg, 100);
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Bytes(encoded.ToArray(), webp ? "image/webp" : "image/jpeg"));
        }));
        await using var renderer = new PageRenderService(
            new OnlineComicDocument("test", "comic", "chapter", [Page()], cache));
        var plain = RenderRequest.FullPage(0, 256);
        var settings = new PageLayoutSettings(1024, 768, FitMode.FitPage, 1, 1.5, EnhanceMonochrome: true);
        var enhanced = RenderRequest.ForReader(0, 256, 64, settings, RenderPriority.Prefetch);
        var original = await renderer.GetAsync(plain, default);
        var before = original.Page.Pixels.ToArray();
        var processed = await renderer.GetAsync(enhanced, default);

        Assert.False(processed.CacheHit);
        Assert.True(WpfBitmapAdapter.TryGetCached(processed.Page, out var bitmap));
        Assert.True(bitmap?.IsFrozen);
        var offset = (256 * 20 + 128) * 4;
        Assert.True(processed.Page.Pixels[offset] > before[offset]);
        Assert.True(processed.Page.Pixels[offset - 4] < before[offset - 4]);
        Assert.True(renderer.TryGetCached(enhanced with { Priority = RenderPriority.Immediate }, out var hit));
        Assert.Same(processed.Page, hit!.Page);
        var restored = await renderer.GetAsync(plain, default);
        Assert.Same(original.Page, restored.Page);
        Assert.Equal(before, restored.Page.Pixels);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComicHd_ProcessesNativeImageAndCachesOnlyTheFinalDisplaySize(bool webp)
    {
        using var folder = new TestFolder();
        var data = EncodeImage(201, 300, new SKColor(172, 93, 56),
            webp ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Jpeg);
        var downloads = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref downloads);
            return Task.FromResult(Bytes(data, webp ? "image/webp" : "image/jpeg"));
        }));
        var calls = 0;
        var document = new OnlineComicDocument("test", "book", "1", [Page()], cache);
        await using var renderer = new PageRenderService(document, aiProcessor: (input, request, token) =>
        {
            Assert.True(request.ComicHd);
            Assert.Equal((201, 300), (input.Width, input.Height));
            calls++;
            return ComicPageProcessor.Apply(input, request, token);
        });
        var layout = new PageLayoutSettings(800, 1000, FitMode.FitPage, 1, 1.5);
        var width = layout.GetPixelWidth(252.8);
        var original = RenderRequest.ForReader(0, width, 377, layout, RenderPriority.Visible);
        var hd = RenderRequest.ForReader(0, width, 377, layout with { ComicHd = true }, RenderPriority.Prefetch);
        var plain = await renderer.GetAsync(original, default);
        var processed = await renderer.GetAsync(hd, default);
        Assert.Equal((379, 566), (plain.Page.Width, plain.Page.Height));
        Assert.Equal((379, 566), (processed.Page.Width, processed.Page.Height));
        Assert.Equal(new PageSize(201, 300), renderer.Snapshot.Pages[0].Size);
        Assert.True(WpfBitmapAdapter.ToBitmapSource(processed.Page).IsFrozen);
        var center = (283 * 379 + 189) * 4;
        Assert.InRange(processed.Page.Pixels[center], (byte)50, (byte)62);
        Assert.InRange(processed.Page.Pixels[center + 2], (byte)165, (byte)179);
        var visible = await renderer.GetAsync(hd with { Priority = RenderPriority.Immediate }, default);
        Assert.Same(processed.Page, visible.Page);
        Assert.Same(plain.Page, (await renderer.GetAsync(original, default)).Page);
        Assert.False(renderer.IsCached(hd with { Flags = RenderFlags.Annotations | RenderFlags.AiDenoise }));
        Assert.False((await renderer.GetAsync(hd with { Purpose = RenderPurpose.Thumbnail }, default)).Request.UsesAi);
        Assert.False((await renderer.GetAsync(hd with { Region = new PageRegion(0, 0, .5, .5) }, default)).Request.UsesAi);
        Assert.Equal(1, calls);
        Assert.Equal(1, downloads);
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

    [Theory]
    [InlineData("https://edge.cdn2.test/img.jpg")]
    [InlineData("http://cdn1.test/img.jpg")]
    public async Task CrossOriginImageRedirectStripsCredentials(string destination)
    {
        using var folder = new TestFolder();
        var calls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((request, _) =>
        {
            calls++;
            if (calls == 1)
            {
                Assert.True(request.Headers.Contains("Cookie"));
                Assert.True(request.Headers.Contains("Authorization"));
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(destination);
                return Task.FromResult(redirect);
            }
            Assert.Equal(new Uri(destination), request.RequestUri);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.Equal("https://example.test/chapter", request.Headers.Referrer!.ToString());
            return Task.FromResult(Bytes([9, 8, 7]));
        }));
        var page = new OnlinePage("1", new Uri("https://cdn1.test/img.jpg"), 0, 0, new Dictionary<string, string>
        {
            ["Referer"] = "https://example.test/chapter",
            ["Cookie"] = "secret=1",
            ["Authorization"] = "Bearer secret"
        });
        Assert.Equal(new byte[] { 9, 8, 7 }, await cache.GetAsync("test", page, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DiskCachedPrefetch_BypassesOccupiedBackgroundSlots()
    {
        using var folder = new TestFolder();
        var cachedPage = Page("cached");
        using (var seed = new OnlineImageCache(folder.Path, new StubHandler((_, _) => Task.FromResult(Bytes([4, 5, 6])))))
        {
            Assert.Equal(new byte[] { 4, 5, 6 }, await seed.GetAsync("test", cachedPage, default));
        }

        using var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (_, token) =>
        {
            entered.Release();
            await release.Task.WaitAsync(token);
            return Bytes([1]);
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        // Wait briefly for background disk index warmup to discover the pre-existing file.
        var warmupDeadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < warmupDeadline)
        {
            var slow = Enumerable.Range(0, 4).Select(i =>
                cache.GetAsync("test", Page($"slow{i}"), OnlineImagePriority.Prefetch, timeout.Token)).ToArray();
            for (var i = 0; i < 4; i++) await entered.WaitAsync(timeout.Token);

            // Even with all 4 background slots blocked on the network, a disk-cached prefetch returns immediately.
            var bytes = await cache.GetAsync("test", cachedPage, OnlineImagePriority.Prefetch, timeout.Token)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new byte[] { 4, 5, 6 }, bytes);
            release.SetResult();
            await Task.WhenAll(slow);
            return;
        }
    }

    [Fact]
    public async Task WriteBehindCache_PersistsAsynchronouslyAndInvalidationPreventsResurrection()
    {
        using var folder = new TestFolder();
        var calls = 0;
        using (var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            return Task.FromResult(Bytes([(byte)n, 2, 3]));
        }), writeThrough: false, prefetchIntervalMs: 0))
        {
            var page = Page("wb");
            var first = await cache.GetAsync("test", page, OnlineImagePriority.Visible, default);
            Assert.Equal(new byte[] { 1, 2, 3 }, first);
            await cache.FlushPendingWritesAsync();
            Assert.Single(Directory.GetFiles(folder.Path, "*.image"));

            await cache.InvalidateAsync("test", page, default);
            Assert.Empty(Directory.GetFiles(folder.Path, "*.image"));

            var second = await cache.GetAsync("test", page, OnlineImagePriority.Visible, default);
            Assert.Equal(new byte[] { 2, 2, 3 }, second);
            Assert.Equal(2, calls);
        }

        // Dispose must flush pending writes so reopened instances read from disk without network.
        using var reopened = new OnlineImageCache(folder.Path,
            new StubHandler((_, _) => throw new InvalidOperationException("Network must not be used")));
        Assert.Equal(new byte[] { 2, 2, 3 }, await reopened.GetAsync("test", Page("wb"), default));
    }

    [Fact]
    public void ComicHttpClient_ConfiguresHttp2WithFallback()
    {
        using var client = ComicHttpClient.Create();
        Assert.Equal(HttpVersion.Version20, client.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, client.DefaultVersionPolicy);
        using var request = ComicHttpClient.CreateRequest(client, HttpMethod.Get, new Uri("https://example.test/1"));
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, request.VersionPolicy);
    }
}
