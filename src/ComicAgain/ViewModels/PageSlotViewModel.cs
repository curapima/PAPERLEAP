using System.Windows.Media.Imaging;
using ComicAgain.Domain;

namespace ComicAgain.ViewModels;

public sealed class PageSlotViewModel : ObservableObject
{
    private BitmapSource? _image;
    // A newly-created spread is measured before MainWindow's debounced layout
    // pass supplies its fitted size. Large placeholder dimensions here can
    // briefly overflow the ScrollViewer, make its vertical scrollbar appear,
    // and shift the centered page horizontally just before navigation.
    private double _displayWidth;
    private double _displayHeight;

    public PageSlotViewModel(int pageIndex, PageSize pageSize)
    {
        PageIndex = pageIndex;
        PageSize = pageSize;
    }

    public int PageIndex { get; }

    public PageSize PageSize { get; }

    public BitmapSource? Image
    {
        get => _image;
        set => SetProperty(ref _image, value);
    }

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
