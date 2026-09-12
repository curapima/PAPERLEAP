namespace PAPERLEAP.Domain;

public static class ComicFileTypes
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".cbz", ".7z"
    };

    public static bool IsPdf(string path) => HasExtension(path, ".pdf");

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    public static bool IsArchive(string path) => ArchiveExtensions.Contains(Path.GetExtension(path));

    public static bool IsSevenZip(string path) => HasExtension(path, ".7z");

    public static bool IsSupportedBookFile(string path) =>
        IsPdf(path) || IsImage(path) || IsArchive(path);

    public static string GetTypeLabel(string path)
    {
        if (IsPdf(path)) return "PDF 漫画";
        if (IsArchive(path)) return IsSevenZip(path) ? "7Z 漫画" : "ZIP/CBZ 漫画";
        if (IsImage(path)) return "图片漫画";
        return "漫画";
    }

    private static bool HasExtension(string path, string extension) =>
        string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
}
