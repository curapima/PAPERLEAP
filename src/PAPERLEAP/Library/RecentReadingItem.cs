using System.Windows.Media.Imaging;
using PAPERLEAP.Online;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Library;

public sealed class RecentReadingItem : ObservableObject
{
    private BitmapSource? _cover;
    public OnlineShelfEntry? OnlineEntry { get; init; }
    public LocalReadingProgress? LocalProgress { get; init; }
    public string Title => OnlineEntry?.Comic.Title ?? Path.GetFileNameWithoutExtension(LocalProgress!.Path);
    public string SourceLabel => OnlineEntry?.SourceName ?? "本地漫画";
    public DateTimeOffset ReadAt => OnlineEntry?.Progress?.ReadAt ?? LocalProgress!.UpdatedAt;
    public string ProgressLabel => OnlineEntry?.Progress is { } online
        ? $"{online.ChapterTitle} · 第 {online.PageIndex + 1} / {online.PageCount} 页"
        : $"第 {LocalProgress!.PageIndex + 1} / {LocalProgress.PageCount} 页";
    public BitmapSource? Cover { get => _cover; set => SetProperty(ref _cover, value); }
}
