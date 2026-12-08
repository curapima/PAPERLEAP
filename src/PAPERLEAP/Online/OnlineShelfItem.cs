using System.Windows.Media.Imaging;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Online;

public sealed class OnlineShelfItem(OnlineShelfEntry entry) : ObservableObject
{
    private BitmapSource? _cover;
    public OnlineShelfEntry Entry { get; } = entry;
    public string Title => Entry.Comic.Title;
    public string SourceName => Entry.SourceName;
    public string ReadLabel => Entry.Progress is null ? "开始阅读" : "继续阅读";
    public string ProgressLabel => Entry.Progress is { } p
        ? $"{p.ChapterTitle} · 第 {p.PageIndex + 1} / {p.PageCount} 页" : "尚未开始阅读";
    public double ProgressPercent => Entry.Progress is { } p && p.PageCount > 0
        ? 100d * Math.Clamp(p.PageIndex + 1, 0, p.PageCount) / p.PageCount
        : 0;
    public BitmapSource? Cover { get => _cover; set => SetProperty(ref _cover, value); }

    public static byte[] EncodeCover(BitmapSource cover)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(cover));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static Task<BitmapSource?> LoadCoverAsync(string path) => Task.Run<BitmapSource?>(() =>
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 240;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    });
}
