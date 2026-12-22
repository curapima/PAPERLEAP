using System.IO;
using PAPERLEAP.Domain;

namespace Paperleap.Mobile;

internal sealed record FolderLink(string Address, string Title);
internal sealed record LibraryLocation(string Root, FolderLink[] Path, bool ImagesOnly = false);
internal sealed record DirectoryItem(string Address, string Name, bool Folder);

internal enum LibrarySort { Natural, Recent, Reverse, Unread }

// A tree grant can cover many volumes. Persist only the route to a read volume,
// never the entire listing, so a fresh visit can discover new files.
internal sealed record LibraryIndex(DirectoryItem[] Entries, int ImageCount)
{
    public static LibraryIndex Create(IEnumerable<DirectoryItem> items)
    {
        int images = 0;
        var entries = new List<DirectoryItem>();
        foreach (var item in items.DistinctBy(i => i.Address))
        {
            if (item.Name.StartsWith('.') || item.Name == "__MACOSX") continue;
            if (item.Folder || ComicFileTypes.IsPdf(item.Name) || ComicFileTypes.IsArchive(item.Name))
                entries.Add(item);
            else if (PageLimits.IsImage(item.Name)) images++;
        }
        return new LibraryIndex(entries.OrderBy(i => i.Name, NaturalStringComparer.Instance)
            .ThenBy(i => i.Name, StringComparer.Ordinal).ToArray(), images);
    }

    public BookEntry[] Volumes(LibraryLocation route)
    {
        var books = Entries.Select(item => new BookEntry(item.Address,
            item.Folder ? item.Name : Path.GetFileNameWithoutExtension(item.Name),
            Location: route with { ImagesOnly = item.Folder })).ToList();
        if (ImageCount > 0)
        {
            var here = route.Path[^1];
            books.Insert(0, new BookEntry(here.Address, here.Title,
                Location: route with { ImagesOnly = true }));
        }
        return books.ToArray();
    }

    public static BookEntry[] Filter(IEnumerable<BookEntry> books, IReadOnlyList<BookEntry> history,
        string query, LibrarySort sort)
    {
        var rank = history.Select((b, i) => (b.Id, i)).ToDictionary(p => p.Id, p => p.i);
        var filtered = books.Where(b => b.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
        return (sort switch
        {
            LibrarySort.Recent => filtered.OrderBy(b => rank.GetValueOrDefault(b.Id, int.MaxValue)),
            LibrarySort.Reverse => filtered.OrderByDescending(b => b.Title, NaturalStringComparer.Instance),
            LibrarySort.Unread => filtered.Where(b => !rank.TryGetValue(b.Id, out var i) || history[i].Count <= 0),
            _ => filtered.OrderBy(b => b.Title, NaturalStringComparer.Instance)
        }).ToArray();
    }
}

internal sealed record ReadingOrder(string Unit, string[] Titles, int Position, Action<int> Open,
    int[]? SourcePositions = null)
{
    public Action<int, bool>? Prefetch { get; init; }
    public Action? OpenPrevious { get; init; }
    public bool StartBackward { get; init; }
    public bool HasNext => Position + 1 < Titles.Length;
    public bool CanContinue => HasNext && (SourcePositions == null ||
        SourcePositions[Position + 1] == SourcePositions[Position] + 1);
}
