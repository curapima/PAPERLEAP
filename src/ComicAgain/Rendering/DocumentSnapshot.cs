using ComicAgain.Domain;

namespace ComicAgain.Rendering;

public sealed record PageMetadata(int PageIndex, PageSize Size, int RotationDegrees = 0);

public sealed record DocumentSnapshot(
    string FilePath,
    long FileLength,
    DateTime LastWriteTimeUtc,
    IReadOnlyList<PageMetadata> Pages)
{
    public int PageCount => Pages.Count;
}
