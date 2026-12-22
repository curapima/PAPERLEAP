using System.Text.Json;

namespace Paperleap.Mobile;

// Id is a SAF URI for local books and a stable source + series key for online titles.
internal sealed record BookEntry(string Id, string Title, string? Source = null,
    string? ComicId = null, string? ChapterId = null, string? ChapterTitle = null,
    string? CoverUrl = null, int Page = 0, int Count = 0, LibraryLocation? Location = null)
{
    public const string GuideId = "paperleap://sample";
    public static BookEntry Guide => new(GuideId, "纸间漫游");

    public int ResumeIndex(int count) => Math.Clamp(Page, 0, Math.Max(0, count - 1));
}

internal sealed class Bookshelf
{
    private readonly List<BookEntry> _books = [];
    public IReadOnlyList<BookEntry> Books => _books;

    public BookEntry? Find(string id) => _books.Find(b => b.Id == id);

    public void Remember(BookEntry book)
    {
        Remove(book.Id);
        _books.Insert(0, book);
    }

    public void Remove(string id) => _books.RemoveAll(b => b.Id == id);

    public string Save() => JsonSerializer.Serialize(_books);

    public static Bookshelf Load(string? json)
    {
        var result = new Bookshelf();
        if (string.IsNullOrEmpty(json)) return result;
        try
        {
            var entries = JsonSerializer.Deserialize<List<BookEntry?>>(json);
            if (entries is null) return result;
            var seen = new HashSet<string>();
            foreach (var entry in entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Id) ||
                    string.IsNullOrWhiteSpace(entry.Title) || !seen.Add(entry.Id)) continue;
                result._books.Add(entry with { Page = entry.ResumeIndex(entry.Count), Count = Math.Max(0, entry.Count) });
            }
        }
        catch (JsonException) { /* An unreadable preference must not prevent launch. */ }
        return result;
    }
}
