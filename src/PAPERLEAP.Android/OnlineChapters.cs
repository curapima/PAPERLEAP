using System.IO;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

// Reversing the directory changes its presentation only. Next always follows source
// order within one group (e.g. single volumes, chapters, or a particular translation).
internal sealed class OnlineChapters
{
    public IReadOnlyList<OnlineChapter[]> Groups { get; }
    public int GroupIndex { get; set; }
    public bool Descending { get; set; }
    public OnlineChapter? Last { get; set; }
    public OnlineChapter[] Group => Groups[GroupIndex];
    public OnlineChapter Start => Last is not null && Last.Group == Group[0].Group ? Last : Group[0];
    public OnlineChapter this[int index] => Descending ? Group[^(index + 1)] : Group[index];

    public OnlineChapters(IReadOnlyList<OnlineChapter> chapters, string? lastId)
    {
        if (chapters.Count == 0) throw new InvalidDataException("这本漫画暂时没有可读章节。");
        Groups = chapters.GroupBy(c => c.Group).Select(g => g.ToArray()).ToArray();
        Last = chapters.FirstOrDefault(c => c.Id == lastId);
        if (Last is null) return;
        GroupIndex = Enumerable.Range(0, Groups.Count).First(i => Groups[i][0].Group == Last.Group);
    }

    public OnlineChapter? Next(OnlineChapter chapter)
    {
        var index = Array.IndexOf(Group, chapter);
        return index >= 0 && index + 1 < Group.Length ? Group[index + 1] : null;
    }
}
