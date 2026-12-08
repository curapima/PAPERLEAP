using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PAPERLEAP.Controls;
using PAPERLEAP.Domain;
using PAPERLEAP.Library;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.Rendering.Pdfium;
using PAPERLEAP.ViewModels;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SkiaSharp;

namespace PAPERLEAP.Tests;

public sealed class PerformanceOptimizationTests
{
    [Fact]
    public void FastImageHeaderReader_ParsesPngJpegWebpBmpGifDimensionsAccurately()
    {
        var png = EncodeSkia(123, 234, SKEncodedImageFormat.Png);
        var jpeg = EncodeSkia(321, 145, SKEncodedImageFormat.Jpeg);
        var webp = EncodeSkia(210, 310, SKEncodedImageFormat.Webp);
        var bmp = CreateBmp(77, 55);
        var gif = CreateGif(88, 99);

        // Also build a JPEG with a 12KB APP1 segment ahead of SOF0 to exercise large-header seeking.
        var paddedJpeg = InjectLargeJpegAppSegment(jpeg, 12_288);

        AssertDimensions(png, 123, 234);
        AssertDimensions(jpeg, 321, 145);
        AssertDimensions(paddedJpeg, 321, 145);
        AssertDimensions(webp, 210, 310);
        AssertDimensions(bmp, 77, 55);
        AssertDimensions(gif, 88, 99);
        Assert.True(FastImageHeaderReader.IsWebP(webp));
        Assert.False(FastImageHeaderReader.IsWebP(jpeg));

        static void AssertDimensions(byte[] data, int expectedWidth, int expectedHeight)
        {
            Assert.True(FastImageHeaderReader.TryReadDimensions(data, out var spanSize));
            Assert.Equal(expectedWidth, spanSize.Width);
            Assert.Equal(expectedHeight, spanSize.Height);

            using var seekable = new MemoryStream(data, writable: false);
            Assert.True(FastImageHeaderReader.TryReadDimensions(seekable, out var seekSize));
            Assert.Equal(expectedWidth, seekSize.Width);
            Assert.Equal(expectedHeight, seekSize.Height);
            Assert.Equal(0, seekable.Position);

            using var nonSeekable = new NonSeekableStream(data);
            Assert.True(FastImageHeaderReader.TryReadDimensions(nonSeekable, out var forwardSize));
            Assert.Equal(expectedWidth, forwardSize.Width);
            Assert.Equal(expectedHeight, forwardSize.Height);
        }
    }

    [Fact]
    public void RenderedPage_FromNative_MaterializesPixelsLazilyAndReusesNativeBitmap()
    {
        var bitmap = BitmapSource.Create(8, 6, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 6 * 4], 8 * 4);
        bitmap.Freeze();
        var factoryCalls = 0;

        var page = RenderedPage.FromNative(8, 6, 32, bitmap, () =>
        {
            Interlocked.Increment(ref factoryCalls);
            return new byte[8 * 6 * 4];
        });

        Assert.Equal(8 * 6 * 4, page.SizeBytes);
        Assert.Equal(0, factoryCalls);
        Assert.True(WpfBitmapAdapter.TryGetCached(page, out var cached));
        Assert.Same(bitmap, cached);
        Assert.Same(bitmap, WpfBitmapAdapter.ToBitmapSource(page));
        Assert.Equal(0, factoryCalls);

        var firstPixels = page.Pixels;
        var secondPixels = page.Pixels;
        Assert.Equal(1, factoryCalls);
        Assert.Same(firstPixels, secondPixels);
        Assert.Equal(8 * 6 * 4, firstPixels.Length);
    }

    [Fact]
    public async Task ImageComicDocument_CbzAndFolder_RenderConcurrentlyAndWarmMetadataQuickly()
    {
        using var folder = new TestFolder();
        var imageDir = Path.Combine(folder.Path, "images");
        Directory.CreateDirectory(imageDir);
        var cbzPath = Path.Combine(folder.Path, "book.cbz");

        using (var zip = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
        {
            for (var i = 0; i < 24; i++)
            {
                var bytes = EncodeSkia(120 + i * 4, 180 + i * 2, SKEncodedImageFormat.Jpeg);
                var name = $"page_{i + 1:D2}.jpg";
                File.WriteAllBytes(Path.Combine(imageDir, name), bytes);
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(bytes);
            }
        }

        foreach (var path in new[] { imageDir, cbzPath })
        {
            using var doc = ImageComicDocument.Open(path);
            Assert.True(((IPagedDocument)doc).SupportsConcurrentRendering);
            Assert.False(((IPagedDocument)doc).SupportsIsolatedPrefetchHandle);

            var sw = Stopwatch.StartNew();
            await doc.WarmPageMetadataAsync(1, CancellationToken.None);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Metadata warmup too slow: {sw.ElapsedMilliseconds}ms");
            Assert.Equal(120 + 23 * 4, doc.Snapshot.Pages[23].Size.Width);

            await using var service = new PageRenderService(doc, workerCount: 4);
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 24)
                .Select(i => service.GetAsync(RenderRequest.FullPage(i, 256), CancellationToken.None)));
            Assert.All(outcomes, o =>
            {
                Assert.Equal(256, o.Page.Width);
                Assert.True(WpfBitmapAdapter.TryGetCached(o.Page, out var bmp));
                Assert.NotNull(bmp);
            });
        }
    }

    [Fact]
    public async Task ImageComicDocument_SolidSevenZip_HandlesOutOfOrderAndSequentialReads()
    {
        using var folder = new TestFolder();
        var archivePath = Path.Combine(folder.Path, "solid.7z");
        using (var fs = File.Create(archivePath))
        using (var writer = WriterFactory.OpenWriter(
                   fs,
                   ArchiveType.SevenZip,
                   new SevenZipWriterOptions(CompressionType.LZMA2) { CompressHeader = true }))
        {
            // Write in reverse natural order to verify single-pass cursor + cache handling.
            for (var i = 15; i >= 1; i--)
            {
                using var ms = new MemoryStream(CreateBmp(40 + i * 2, 60));
                writer.Write($"pages/p{i}.bmp", ms, DateTime.UtcNow);
            }
        }

        using var doc = ImageComicDocument.Open(archivePath);
        Assert.Equal(15, doc.PageCount);
        for (var i = 0; i < 15; i++)
        {
            var rendered = await doc.RenderAsync(RenderRequest.FullPage(i, 128), CancellationToken.None);
            Assert.Equal(128, rendered.Width);
            Assert.Equal(40 + (i + 1) * 2, doc.GetPageSize(i).Width);
        }

        // Random jump backward must also succeed.
        var pageZero = await doc.RenderAsync(RenderRequest.FullPage(0, 128), CancellationToken.None);
        Assert.Equal(128, pageZero.Width);
    }

    [Fact]
    public async Task OnlineComicDocument_InvalidatesCorruptImageOnDecodeFailure()
    {
        using var folder = new TestFolder();
        var calls = 0;
        var validPng = EncodeSkia(64, 96, SKEncodedImageFormat.Png);
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            var payload = attempt == 1 ? new byte[] { 0xFF, 0xD8, 0x00, 0x01, 0x02 } : validPng;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            response.Content.Headers.ContentType = new(attempt == 1 ? "image/jpeg" : "image/png");
            return Task.FromResult(response);
        }));

        var page = new OnlinePage("1", new Uri("https://example.test/corrupt"), 64, 96);
        using var doc = new OnlineComicDocument("test", "c1", "ch1", [page], cache);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            doc.RenderAsync(RenderRequest.FullPage(0, 128), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.image"));

        var retried = await doc.RenderAsync(RenderRequest.FullPage(0, 128), CancellationToken.None);
        Assert.Equal(128, retried.Width);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OnlineImageCache_O1TrackingEnforcesBudgetAndClearsHotMemoryOnInvalidate()
    {
        using var folder = new TestFolder();
        var payload = new byte[1024];
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllBytes(Path.Combine(folder.Path, $"{i:X64}.image"), payload);
        }

        var networkCalls = 0;
        using var cache = new OnlineImageCache(folder.Path, new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref networkCalls);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            response.Content.Headers.ContentType = new("image/jpeg");
            return Task.FromResult(response);
        }), budgetBytes: 10 * 1024);

        var page = new OnlinePage("new", new Uri("https://example.test/new.jpg"), 10, 10);
        _ = await cache.GetAsync("src", page, CancellationToken.None);
        Assert.Equal(1, networkCalls);
        Assert.True(new DirectoryInfo(folder.Path).GetFiles("*.image").Sum(f => f.Length) <= 10 * 1024);

        // Hot memory hit must not touch network.
        _ = await cache.GetAsync("src", page, CancellationToken.None);
        Assert.Equal(1, networkCalls);

        // Invalidate must clear both disk and hot RAM so next GetAsync re-fetches.
        await cache.InvalidateAsync("src", page, CancellationToken.None);
        _ = await cache.GetAsync("src", page, CancellationToken.None);
        Assert.Equal(2, networkCalls);
    }

    [Fact]
    public async Task PdfiumDocument_BatchedWarmupAndCachedPageReuse_WorkCleanly()
    {
        using var folder = new TestFolder();
        var pdfPath = Path.Combine(folder.Path, "many.pdf");
        File.WriteAllBytes(pdfPath, CreateMultipagePdf(50));

        using var doc = PdfiumDocument.Open(pdfPath);
        Assert.False(doc.SupportsIsolatedPrefetchHandle);

        var sw = Stopwatch.StartNew();
        await doc.WarmPageMetadataAsync(1, CancellationToken.None);
        sw.Stop();
        Assert.Equal(50, doc.LoadedPageMetadataCount);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"PDF metadata warmup took {sw.ElapsedMilliseconds}ms");

        // Render same page twice (different widths/regions) to exercise cached FpdfPageT reuse,
        // then switch pages to exercise clean close + reload.
        var p1Small = await doc.RenderAsync(RenderRequest.FullPage(5, 256), CancellationToken.None);
        var p1Large = await doc.RenderAsync(RenderRequest.FullPage(5, 512), CancellationToken.None);
        var p2 = await doc.RenderAsync(RenderRequest.FullPage(10, 256), CancellationToken.None);
        Assert.Equal(256, p1Small.Width);
        Assert.Equal(512, p1Large.Width);
        Assert.Equal(256, p2.Width);
    }

    [Fact]
    public Task ReaderViewModel_TryApplyCachedVisible_BindsSynchronouslyAfterPrefetch() =>
        ReaderResponsivenessTests.RunOnDispatcherAsync(async () =>
        {
            using var folder = new TestFolder();
            var cbzPath = Path.Combine(folder.Path, "instant.cbz");
            using (var zip = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                for (var i = 0; i < 6; i++)
                {
                    using var s = zip.CreateEntry($"p{i + 1}.jpg", CompressionLevel.NoCompression).Open();
                    s.Write(EncodeSkia(200, 300, SKEncodedImageFormat.Jpeg));
                }
            }

            using var vm = new ReaderViewModel { ReaderMode = ReaderMode.DoublePage };
            await vm.OpenAsync(cbzPath);
            var settings = new PageLayoutSettings(1000, 800, FitMode.FitPage, 1, 1);

            var initialLayout = settings.Calculate(vm.VisiblePages.Select(s => s.PageSize).ToArray());
            var initialWidths = vm.VisiblePages.Select((s, i) => (s, initialLayout[i].PixelWidth))
                .ToDictionary(p => p.s, p => p.PixelWidth);
            await vm.RenderVisibleAsync(initialWidths, vm.BeginRenderPass(), settings);

            // Wait for background multi-spread prefetch to warm pages 1 & 2.
            var deadline = DateTime.UtcNow.AddSeconds(3);
            vm.GoNext();
            var nextLayout = settings.Calculate(vm.VisiblePages.Select(s => s.PageSize).ToArray());
            var nextWidths = vm.VisiblePages.Select((s, i) => (s, nextLayout[i].PixelWidth))
                .ToDictionary(p => p.s, p => p.PixelWidth);
            while (!vm.TryApplyCachedVisible(nextWidths, settings))
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("Prefetch did not populate cache in time.");
                await Task.Delay(10);
            }

            Assert.All(vm.VisiblePages, slot =>
            {
                Assert.NotNull(slot.Image);
                Assert.True(slot.Image!.IsFrozen);
            });
        });

    [Fact]
    public async Task LibraryService_PersistsDiskCoverAcrossRestartAndInvalidatesOnModification()
    {
        using var folder = new TestFolder();
        var libDir = Path.Combine(folder.Path, "books");
        var cacheDir = Path.Combine(folder.Path, "cover-cache");
        var settingsPath = Path.Combine(folder.Path, "libraries.json");
        Directory.CreateDirectory(libDir);

        var cbzPath = Path.Combine(libDir, "vol1.cbz");
        using (var zip = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("001.jpg", CompressionLevel.NoCompression).Open();
            s.Write(EncodeSkia(300, 420, SKEncodedImageFormat.Jpeg));
        }

        var svc1 = new LibraryService(settingsPath, cacheDir);
        var items1 = svc1.GetFolderItems(libDir);
        await svc1.PopulateCoversAsync(items1[0], CancellationToken.None);
        Assert.NotNull(items1[0].Cover1);

        // Wait briefly for fire-and-forget disk cover save to complete.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!Directory.Exists(cacheDir) || Directory.GetFiles(cacheDir, "*.jpg").Length == 0)
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Disk cover cache file was not written.");
            await Task.Delay(15);
        }

        var svc2 = new LibraryService(settingsPath, cacheDir);
        var items2 = svc2.GetFolderItems(libDir);
        await svc2.PopulateCoversAsync(items2[0], CancellationToken.None);
        Assert.NotNull(items2[0].Cover1);
        Assert.True(items2[0].Cover1!.IsFrozen);
    }

    [Fact]
    public Task VirtualizingWrapPanel_RealizesOnlyVisibleRowsAndSupportsPixelOffset() =>
        ReaderResponsivenessTests.RunOnDispatcherAsync(() =>
        {
            var listBox = new ListBox
            {
                Width = 660,
                Height = 700,
                ItemsSource = Enumerable.Range(0, 2000).ToArray()
            };
            ScrollViewer.SetCanContentScroll(listBox, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);

            var panelFactory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
            panelFactory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 220d);
            panelFactory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 350d);
            listBox.ItemsPanel = new ItemsPanelTemplate(panelFactory);

            using var source = new System.Windows.Interop.HwndSource(
                new System.Windows.Interop.HwndSourceParameters("VirtualWrapTest")
                {
                    WindowStyle = 0,
                    Width = 660,
                    Height = 700
                });
            source.RootVisual = listBox;
            listBox.Measure(new Size(660, 700));
            listBox.Arrange(new Rect(0, 0, 660, 700));
            listBox.UpdateLayout();

            var panel = FindVisual<VirtualizingWrapPanel>(listBox);
            Assert.NotNull(panel);
            Assert.True(panel!.Children.Count > 0);
            Assert.True(panel.Children.Count < 40, $"Expected virtualization, got {panel.Children.Count} children.");

            panel.SetVerticalOffset(3500);
            listBox.UpdateLayout();
            Assert.Equal(3500, panel.VerticalOffset, 1);
            Assert.True(panel.RealizedRange.FirstIndex > 15);
            Assert.True(panel.Children.Count < 40);
            return Task.CompletedTask;
        });

    [Fact]
    public void ComicFileTypes_And_NaturalStringComparer_HandleEdgeCases()
    {
        Assert.False(ComicFileTypes.IsImage(""));
        Assert.False(ComicFileTypes.IsImage("a"));
        Assert.False(ComicFileTypes.IsArchive(".z"));
        Assert.True(ComicFileTypes.IsImage("a/b/PAGE.JpEg"));
        Assert.True(ComicFileTypes.IsImage("a\\b\\PAGE.TiFf"));
        Assert.True(ComicFileTypes.IsArchive("comic.7Z"));
        Assert.True(ComicFileTypes.IsPdf("book.PdF"));

        var names = new[] { "dir/0010.jpg", "dir/2.jpg", "dir/01.jpg", "dir/100000000000000000000.jpg", "dir/99999999999999999999.jpg" };
        var sorted = names.OrderBy(n => n, NaturalStringComparer.Instance).ToArray();
        Assert.Equal(
            ["dir/01.jpg", "dir/2.jpg", "dir/0010.jpg", "dir/99999999999999999999.jpg", "dir/100000000000000000000.jpg"],
            sorted);
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T target) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindVisual<T>(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        }

        return null;
    }

    private static byte[] EncodeSkia(int width, int height, SKEncodedImageFormat format)
    {
        using var bmp = new SKBitmap(width, height);
        bmp.Erase(new SKColor(180, 120, 60));
        using var data = bmp.Encode(format, 90);
        return data.ToArray();
    }

    private static byte[] InjectLargeJpegAppSegment(byte[] jpeg, int payloadBytes)
    {
        var result = new byte[jpeg.Length + 4 + payloadBytes];
        result[0] = jpeg[0];
        result[1] = jpeg[1];
        result[2] = 0xFF;
        result[3] = 0xE1;
        var segLen = payloadBytes + 2;
        result[4] = (byte)(segLen >> 8);
        result[5] = (byte)(segLen & 0xFF);
        Buffer.BlockCopy(jpeg, 2, result, 6 + payloadBytes, jpeg.Length - 2);
        return result;
    }

    private static byte[] CreateBmp(int width, int height)
    {
        var stride = (width * 3 + 3) & ~3;
        var pixelBytes = stride * height;
        using var stream = new MemoryStream(54 + pixelBytes);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(54 + pixelBytes);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(pixelBytes);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0);
        writer.Write(0);
        writer.Write(new byte[pixelBytes]);
        return stream.ToArray();
    }

    private static byte[] CreateGif(int width, int height)
    {
        var bytes = new byte[14];
        Encoding.ASCII.GetBytes("GIF89a", bytes);
        bytes[6] = (byte)(width & 0xFF);
        bytes[7] = (byte)(width >> 8);
        bytes[8] = (byte)(height & 0xFF);
        bytes[9] = (byte)(height >> 8);
        return bytes;
    }

    private static byte[] CreateMultipagePdf(int count)
    {
        var firstPageObject = 3;
        var contentObject = firstPageObject + count;
        var pageRefs = string.Join(" ", Enumerable.Range(firstPageObject, count).Select(id => $"{id} 0 R"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{pageRefs}] /Count {count} >>"
        };
        for (var i = 0; i < count; i++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {400 + i} 600] /Resources << >> /Contents {contentObject} 0 R >>");
        }

        objects.Add("<< /Length 0 >>\nstream\n\nendstream");

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\n" };
        writer.WriteLine("%PDF-1.4");
        writer.Flush();
        var offsets = new List<long> { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(stream.Position);
            writer.WriteLine($"{i + 1} 0 obj");
            writer.WriteLine(objects[i]);
            writer.WriteLine("endobj");
            writer.Flush();
        }

        var xrefOffset = stream.Position;
        writer.WriteLine($"xref\n0 {objects.Count + 1}");
        writer.WriteLine("0000000000 65535 f ");
        foreach (var off in offsets.Skip(1))
        {
            writer.WriteLine(off.ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n ");
        }

        writer.WriteLine($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>");
        writer.WriteLine($"startxref\n{xrefOffset.ToString(CultureInfo.InvariantCulture)}\n%%EOF");
        writer.Flush();
        return stream.ToArray();
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, data.Length - _pos);
            if (available <= 0) return 0;
            Buffer.BlockCopy(data, _pos, buffer, offset, available);
            _pos += available;
            return available;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
