using System.IO.Compression;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;

namespace PAPERLEAP.Tests;

public sealed class ImageComicDocumentTests
{
    [Fact]
    public async Task ImageFolder_UsesNaturalPageOrderAndRendersBgra()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "10.bmp"), CreateBmp(20, 10));
            File.WriteAllBytes(Path.Combine(directory, "2.bmp"), CreateBmp(12, 6));

            using var document = ImageComicDocument.Open(directory);
            var rendered = await document.RenderAsync(RenderRequest.FullPage(0, 128), CancellationToken.None);

            Assert.Equal(2, document.PageCount);
            Assert.Equal(12, document.GetPageSize(0).Width);
            Assert.Equal(6, document.GetPageSize(0).Height);
            Assert.Equal(128, rendered.Width);
            Assert.Equal(64, rendered.Height);
            Assert.Equal(rendered.Stride * rendered.Height, rendered.Pixels.Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CbzArchive_ReadsNestedImagesInNaturalOrder()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(directory, "book.cbz");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "chapter/10.bmp", CreateBmp(20, 10));
                WriteEntry(archive, "chapter/2.bmp", CreateBmp(12, 6));
                WriteEntry(archive, "chapter/readme.txt", [1, 2, 3]);
            }

            using var document = ImageComicDocument.Open(archivePath);

            Assert.Equal(2, document.PageCount);
            Assert.Equal(12, document.GetPageSize(0).Width);
            Assert.Equal(20, document.GetPageSize(1).Width);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SevenZipArchive_ReadsAndRendersImagesInNaturalOrder()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(directory, "book.7z");
            using (var archiveStream = File.Create(archivePath))
            using (var writer = WriterFactory.OpenWriter(
                       archiveStream,
                       ArchiveType.SevenZip,
                       new SevenZipWriterOptions(CompressionType.LZMA2) { CompressHeader = true }))
            {
                WriteSevenZipEntry(writer, "pages/10.bmp", CreateBmp(20, 10));
                WriteSevenZipEntry(writer, "pages/2.bmp", CreateBmp(12, 6));
            }

            using var document = ImageComicDocument.Open(archivePath);
            var rendered = await document.RenderAsync(RenderRequest.FullPage(0, 128), CancellationToken.None);

            Assert.Equal(2, document.PageCount);
            Assert.Equal(12, document.GetPageSize(0).Width);
            Assert.Equal(20, document.GetPageSize(1).Width);
            Assert.Equal(128, rendered.Width);
            Assert.Equal(64, rendered.Height);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    private static void WriteSevenZipEntry(IWriter writer, string name, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        writer.Write(name, stream, DateTime.UtcNow);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "PAPERLEAP.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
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
}
