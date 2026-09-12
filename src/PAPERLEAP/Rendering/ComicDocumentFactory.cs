using PAPERLEAP.Domain;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.Rendering.Pdfium;

namespace PAPERLEAP.Rendering;

public static class ComicDocumentFactory
{
    public static bool CanOpen(string path) =>
        (File.Exists(path) && ComicFileTypes.IsSupportedBookFile(path)) ||
        (Directory.Exists(path) && ImageComicDocument.DirectoryContainsImages(path));

    public static IPagedDocument Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (ComicFileTypes.IsPdf(path)) return PdfiumDocument.Open(path);
        if (ComicFileTypes.IsImage(path) || ComicFileTypes.IsArchive(path) || Directory.Exists(path))
        {
            return ImageComicDocument.Open(path);
        }

        throw new NotSupportedException("支持 PDF、常见图片、图片文件夹以及 ZIP/CBZ/7Z 漫画包。");
    }

    public static string GetDisplayName(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).Name
        : Path.GetFileNameWithoutExtension(path);
}
