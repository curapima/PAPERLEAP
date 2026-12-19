using System.Globalization;
using System.Text;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Pdfium;

namespace PAPERLEAP.Tests;

public sealed class PdfiumSmokeTests
{
    [Fact]
    public async Task ShutdownWaitsForOpenDocumentsAndAllowsSubsequentReinitialization()
    {
        var path = Path.Combine(Path.GetTempPath(), $"paperleap-shutdown-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, CreateMinimalPdf());
            using (var document = PdfiumDocument.Open(path))
            {
                PdfiumRuntime.Shutdown();
                Assert.Equal(200, (await document.RenderAsync(RenderRequest.FullPage(0, 200), default)).Width);
                document.Dispose();
            }
            using var reopened = PdfiumDocument.Open(path);
            Assert.Equal(300, (await reopened.RenderAsync(RenderRequest.FullPage(0, 200), default)).Height);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentDocumentsRenderMetadataAndDisposeWithoutNativeRaces()
    {
        var path = Path.Combine(Path.GetTempPath(), $"paperleap-concurrent-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, CreateMultipagePdf([(200, 300), (400, 500)]));
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                for (var pass = 0; pass < 4; pass++)
                {
                    using var document = PdfiumDocument.Open(path);
                    var warm = document.WarmPageMetadataAsync(1, default);
                    var page = await document.RenderAsync(RenderRequest.FullPage(1, 200), default);
                    Assert.Equal(200, page.Width);
                    Assert.Equal(250, page.Height);
                    await warm;
                    Assert.Equal(400, document.GetPageSize(1).Width);
                }
            })));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task OpensAndRendersARealPdfPage()
    {
        var path = Path.Combine(Path.GetTempPath(), $"paperleap-smoke-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, CreateMinimalPdf());
            using var document = PdfiumDocument.Open(path);

            Assert.Equal(1, document.PageCount);
            Assert.Equal(200, document.Snapshot.Pages[0].Size.Width);
            Assert.Equal(300, document.Snapshot.Pages[0].Size.Height);

            var page = await document.RenderAsync(
                RenderRequest.FullPage(0, 400),
                CancellationToken.None);
            Assert.Equal(400, page.Width);
            Assert.Equal(600, page.Height);
            Assert.Equal(page.Stride * page.Height, page.Pixels.Length);
            Assert.Contains(page.Pixels, value => value != byte.MaxValue);

            var tile = await document.RenderAsync(
                new RenderRequest(
                    0,
                    400,
                    new PageRegion(0, 0, 0.5, 0.5),
                    RenderPurpose.Tile),
                CancellationToken.None);
            Assert.Equal(200, tile.Width);
            Assert.Equal(300, tile.Height);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpensWithOnlyCoverMetadata_ThenWarmsRemainingPages()
    {
        var path = Path.Combine(Path.GetTempPath(), $"paperleap-progressive-{Guid.NewGuid():N}.pdf");
        try
        {
            var sizes = new[] { (200, 300), (400, 500), (600, 700), (800, 900) };
            await File.WriteAllBytesAsync(path, CreateMultipagePdf(sizes));
            using var document = PdfiumDocument.Open(path);

            Assert.Equal(sizes.Length, document.PageCount);
            Assert.Equal(1, document.LoadedPageMetadataCount);

            var requestedSize = document.GetPageSize(3);
            Assert.Equal(800, requestedSize.Width);
            Assert.Equal(900, requestedSize.Height);
            Assert.Equal(2, document.LoadedPageMetadataCount);

            await document.WarmPageMetadataAsync(1, CancellationToken.None);
            Assert.Equal(sizes.Length, document.LoadedPageMetadataCount);
            Assert.Equal(400, document.Snapshot.Pages[1].Size.Width);
            Assert.Equal(700, document.Snapshot.Pages[2].Size.Height);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EnhancedPdf_AlignsBothAxesToTheDisplayAndPreservesOriginalAndThumbnail()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "soft.pdf");
        var ramp = "0.08 0.14 0.35 0.65 0.86".Split(' ');
        var content = string.Join("\n", ramp.Select((level, i) =>
            $"{level} g {94 + i} 0 1 300 re f"));
        await File.WriteAllBytesAsync(path, CreateMinimalPdf(content));
        using var document = PdfiumDocument.Open(path);
        var original = RenderRequest.FullPage(0, 200);
        var enhanced = original with { Flags = original.Flags | RenderFlags.EnhanceMonochrome };
        var plain = await document.RenderAsync(original, default);
        var filtered = await document.RenderAsync(enhanced, default);
        Assert.False(plain.Pixels.SequenceEqual(filtered.Pixels));
        var thumbnail = await document.RenderAsync(enhanced with { Purpose = RenderPurpose.Thumbnail }, default);
        Assert.Equal(plain.Pixels, thumbnail.Pixels);

        await using var renderer = new PageRenderService(document);
        var aligned = enhanced with { TargetPixelHeight = 299 };
        var page = (await renderer.GetAsync(aligned, default)).Page;
        Assert.Equal(200, page.Width);
        Assert.Equal(299, page.Height);
        Assert.False(renderer.IsCached(aligned with { TargetPixelHeight = 300 }));
        Assert.False(renderer.IsCached(original));
        var preview = await renderer.GetAsync(aligned with { TargetPixelHeight = 1000 }, default);
        Assert.Equal(300, preview.Page.Height);
        var standard = await renderer.GetAsync(original, default);
        Assert.Equal(256, standard.Page.Width);
    }

    private static byte[] CreateMinimalPdf(string content = "BT /F1 24 Tf 35 150 Td (PAPERLEAP) Tj ET")
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {content.Length + 1} >>\nstream\n{content}\nendstream"
        };

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\n" };
        writer.WriteLine("%PDF-1.4");
        writer.Flush();

        var offsets = new List<long> { 0 };
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(stream.Position);
            writer.WriteLine($"{index + 1} 0 obj");
            writer.WriteLine(objects[index]);
            writer.WriteLine("endobj");
            writer.Flush();
        }

        var xrefOffset = stream.Position;
        writer.WriteLine("xref");
        writer.WriteLine($"0 {objects.Length + 1}");
        writer.WriteLine("0000000000 65535 f ");
        foreach (var offset in offsets.Skip(1))
        {
            writer.WriteLine(offset.ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n ");
        }

        writer.WriteLine("trailer");
        writer.WriteLine($"<< /Size {objects.Length + 1} /Root 1 0 R >>");
        writer.WriteLine("startxref");
        writer.WriteLine(xrefOffset.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine("%%EOF");
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] CreateMultipagePdf(IReadOnlyList<(int Width, int Height)> sizes)
    {
        var firstPageObject = 3;
        var contentObject = firstPageObject + sizes.Count;
        var pageReferences = string.Join(" ", Enumerable.Range(firstPageObject, sizes.Count).Select(id => $"{id} 0 R"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{pageReferences}] /Count {sizes.Count} >>"
        };

        objects.AddRange(sizes.Select(size =>
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {size.Width} {size.Height}] /Resources << >> /Contents {contentObject} 0 R >>"));
        objects.Add("<< /Length 0 >>\nstream\n\nendstream");

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\n" };
        writer.WriteLine("%PDF-1.4");
        writer.Flush();

        var offsets = new List<long> { 0 };
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(stream.Position);
            writer.WriteLine($"{index + 1} 0 obj");
            writer.WriteLine(objects[index]);
            writer.WriteLine("endobj");
            writer.Flush();
        }

        var xrefOffset = stream.Position;
        writer.WriteLine($"xref\n0 {objects.Count + 1}");
        writer.WriteLine("0000000000 65535 f ");
        foreach (var offset in offsets.Skip(1))
        {
            writer.WriteLine(offset.ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n ");
        }

        writer.WriteLine($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>");
        writer.WriteLine($"startxref\n{xrefOffset.ToString(CultureInfo.InvariantCulture)}\n%%EOF");
        writer.Flush();
        return stream.ToArray();
    }
}
