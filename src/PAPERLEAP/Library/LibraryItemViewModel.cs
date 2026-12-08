using System.Windows.Media.Imaging;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Library;

public sealed class LibraryItemViewModel : ObservableObject
{
    private BitmapSource? _cover1;
    private BitmapSource? _cover2;
    private BitmapSource? _cover3;
    private LocalReadingProgress? _progress;
    private bool _isLastRead;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsFolder { get; init; }
    public bool IsRoot { get; init; }
    public bool IsBook => !IsFolder;

    public LocalReadingProgress? Progress
    {
        get => _progress;
        set
        {
            if (!SetProperty(ref _progress, value)) return;
            RaisePropertyChanged(nameof(ProgressPercent));
            RaisePropertyChanged(nameof(HasProgress));
            RaisePropertyChanged(nameof(ProgressLabel));
        }
    }

    public bool IsLastRead
    {
        get => _isLastRead;
        set => SetProperty(ref _isLastRead, value);
    }

    public double ProgressPercent => Progress?.Percent ?? 0;
    public bool HasProgress => ProgressPercent > 0;
    public string ProgressLabel => Progress is { } progress
        ? $"已读 {Math.Min(progress.PageIndex + 1, progress.PageCount)} / {progress.PageCount} 页"
        : "未读";
    public string TypeLabel { get; init; } = string.Empty;

    public BitmapSource? Cover1 { get => _cover1; set => SetProperty(ref _cover1, value); }
    public BitmapSource? Cover2 { get => _cover2; set => SetProperty(ref _cover2, value); }
    public BitmapSource? Cover3 { get => _cover3; set => SetProperty(ref _cover3, value); }
}
