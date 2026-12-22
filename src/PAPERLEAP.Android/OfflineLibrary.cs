using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal sealed record OfflineChapter(string Scope, string Source, string Comic, string Title,
    OnlineChapter Chapter, int Position, string[] Pages)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Key { get; } = KeyFor(Scope, Comic, Chapter?.Id ?? "");
    [System.Text.Json.Serialization.JsonIgnore]
    public string BookId => $"online:{Source}:{Comic}";

    public static string KeyFor(string scope, string comic, string chapter) => Hash([scope, comic, chapter]);
    private static string Hash(string[] parts) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    // Persist the identifiers needed to reacquire a chapter, never a request URL,
    // signed query, cookie, decryption key or other request header.
    public OfflineChapter WithPages(IReadOnlyList<OnlinePage> pages)
    {
        if (pages.Count is < 1 or > PageLimits.MaxPages) throw new InvalidDataException("无可下载的页面或页数超限。");
        return this with { Pages = pages.Select(p => Hash([p.Id, p.Url.AbsolutePath])).ToArray() };
    }
}

internal sealed record DownloadState(OfflineChapter Info, int Saved, long Bytes)
{
    public bool Complete => Saved > 0 && Saved == Info.Pages.Length;
}

// The single download worker is the only writer. A page becomes visible at rename,
// so a process kill, cancellation or full disk cannot mark a partial page as read.
internal sealed class OfflineLibrary(string root)
{
    private readonly Dictionary<string, DownloadState> _chapters = new();
    private readonly object _gate = new();

    private string Folder(OfflineChapter chapter) => Path.Combine(root, chapter.Key);
    private string Page(OfflineChapter chapter, int index) =>
        Path.Combine(Folder(chapter), $"{index}-{chapter.Pages[index]}.image");

    public DownloadState[] Snapshot()
    {
        lock (_gate) return _chapters.Values.ToArray();
    }

    public DownloadState? Find(string key)
    {
        lock (_gate) return _chapters.GetValueOrDefault(key);
    }

    public void Load()
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var path = Path.Combine(dir, "chapter.json");
                if (!File.Exists(path)) continue;
                var entry = JsonSerializer.Deserialize<OfflineChapter>(File.ReadAllBytes(path));
                if (entry?.Chapter?.Id is not { Length: > 0 } || string.IsNullOrEmpty(entry.Source) ||
                    string.IsNullOrEmpty(entry.Scope) || string.IsNullOrEmpty(entry.Comic) ||
                    string.IsNullOrEmpty(entry.Title) || entry.Pages is not { Length: <= PageLimits.MaxPages } ||
                    entry.Pages.Any(p => p is not { Length: 64 } || !p.All(Uri.IsHexDigit)) ||
                    entry.Key != Path.GetFileName(dir)) continue;
                foreach (var temp in Directory.EnumerateFiles(dir, "*.tmp")) File.Delete(temp);
                Index(entry);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged directory must not hide the rest of the offline collection.
            }
        }
    }

    private DownloadState Index(OfflineChapter chapter)
    {
        int count = 0;
        long bytes = 0;
        for (int i = 0; i < chapter.Pages.Length; i++)
        {
            var file = new FileInfo(Page(chapter, i));
            if (!file.Exists || file.Length is <= 0 or > PageLimits.MaxImageBytes) continue;
            count++;
            bytes += file.Length;
        }
        return Update(new DownloadState(chapter, count, bytes));
    }

    private DownloadState Update(DownloadState state)
    {
        lock (_gate) _chapters[state.Info.Key] = state;
        return state;
    }

    public DownloadState Prepare(OfflineChapter chapter)
    {
        var dir = Folder(chapter);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "chapter.json");
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(chapter));
        File.Move(path + ".tmp", path, true);
        var files = Enumerable.Range(0, chapter.Pages.Length).Select(i => Page(chapter, i)).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(dir, "*.image"))
            if (!files.Contains(file)) File.Delete(file);
        return Index(chapter);
    }

    public async Task DownloadAsync(OfflineChapter chapter, IReadOnlyList<OnlinePage> pages,
        Func<OnlinePage, CancellationToken, Task<byte[]>> fetch, Action<DownloadState> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        chapter = chapter.WithPages(pages);
        var state = Prepare(chapter);
        progress(state);
        for (int i = 0; i < pages.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var path = Page(chapter, i);
            if (new FileInfo(path) is { Exists: true, Length: > 0 and <= PageLimits.MaxImageBytes }) continue;
            var bytes = await fetch(pages[i], token).ConfigureAwait(false);
            if (bytes.Length is 0 or > PageLimits.MaxImageBytes) throw new InvalidDataException("图片大小异常。");
            var temp = path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            state = Update(state with { Saved = state.Saved + 1, Bytes = state.Bytes + bytes.Length });
            progress(state);
        }
    }

    public async Task<byte[]> ReadAsync(OfflineChapter chapter, int index, CancellationToken token)
    {
        var path = Page(chapter, index);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > PageLimits.MaxImageBytes)
            throw new InvalidDataException("离线文件缺失，请重新下载。");
        return await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
    }

    public void Invalidate(OfflineChapter chapter, int index)
    {
        lock (_gate)
        {
            if (Find(chapter.Key)?.Info != chapter) return;
            File.Delete(Page(chapter, index));
            Index(chapter);
        }
    }

    public void Remove(OfflineChapter chapter)
    {
        var path = Folder(chapter);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        lock (_gate) _chapters.Remove(chapter.Key);
    }
}
