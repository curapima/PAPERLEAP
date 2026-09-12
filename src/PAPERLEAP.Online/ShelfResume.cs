namespace PAPERLEAP.Online;

public sealed record ShelfChapterSelection(IReadOnlyList<OnlineChapter> Chapters, int Index, int PageIndex);

public static class ShelfResume
{
    public static ShelfChapterSelection Resolve(IReadOnlyList<OnlineChapter> chapters, OnlineReadingProgress? progress)
    {
        if (chapters.Count == 0) throw new InvalidDataException("这个漫画暂时没有可读取的章节。");
        var selected = progress is null ? chapters[0] : chapters.FirstOrDefault(c =>
            c.Id == progress.ChapterId && c.Group == progress.Group);
        if (selected is null)
            throw new InvalidDataException("上次阅读的章节已不在来源的目录中，请点击“选章节”重新选择。原进度仍然保留。");
        var queue = chapters.Where(c => c.Group == selected.Group).ToArray();
        return new(queue, Array.IndexOf(queue, selected), Math.Max(0, progress?.PageIndex ?? 0));
    }
}
