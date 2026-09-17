namespace PAPERLEAP.Online;

public sealed record OnlineComic(string Id, string Title, string? CoverUrl = null);
public sealed record OnlineChapter(string Id, string Title, string Group);
public sealed record OnlineImageEncryption(string KeyHex, string IvHex);
public sealed record OnlinePage(string Id, Uri Url, int Width, int Height,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    // Assigned by the local chapter index, scoped to source, connection, book and chapter.
    public string? OfflineKey { get; init; }
    // Optional AES-CBC encoded data-URI response used by CCC. Stored in the encrypted chapter index.
    public OnlineImageEncryption? Encryption { get; init; }
}
public sealed record ComicSearchResult(IReadOnlyList<OnlineComic> Comics, bool HasMore);

/// <summary>Version 1 source contract. Implementations must support concurrent calls and cancellation.</summary>
public interface IComicSource : IDisposable
{
    string Id { get; }
    string Name { get; }
    Uri Website { get; }
    Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken);
    Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken);
}
