using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;

namespace PAPERLEAP.ViewModels;

public sealed class PageSlotViewModel : ObservableObject
{
    private BitmapSource? _image;
    private PageSize _pageSize;
    private string? _loadError;
    // A newly-created spread is measured before MainWindow's debounced layout
    // pass supplies its fitted size. Large placeholder dimensions here can
    // briefly overflow the ScrollViewer, make its vertical scrollbar appear,
    // and shift the centered page horizontally just before navigation.
    private double _displayWidth;
    private double _displayHeight;

    public PageSlotViewModel(int pageIndex, PageSize pageSize)
    {
        PageIndex = pageIndex;
        _pageSize = pageSize;
    }

    public int PageIndex { get; }

    public PageSize PageSize
    {
        get => _pageSize;
        set => SetProperty(ref _pageSize, value);
    }

    public BitmapSource? Image
    {
        get => _image;
        set
        {
            if (SetProperty(ref _image, value)) RaisePropertyChanged(nameof(IsLoading));
        }
    }

    public string? LoadError
    {
        get => _loadError;
        set
        {
            if (!SetProperty(ref _loadError, value)) return;
            RaisePropertyChanged(nameof(IsLoading));
            RaisePropertyChanged(nameof(HasError));
            RaisePropertyChanged(nameof(LoadingText));
        }
    }

    public bool IsLoading => Image is null && LoadError is null;
    public bool HasError => LoadError is not null;
    public string LoadingText => LoadError is null ? "正在加载页面…" : "页面加载失败";

    public double DisplayWidth
    {
        get => _displayWidth;
        set => SetProperty(ref _displayWidth, value);
    }

    public double DisplayHeight
    {
        get => _displayHeight;
        set => SetProperty(ref _displayHeight, value);
    }
}
