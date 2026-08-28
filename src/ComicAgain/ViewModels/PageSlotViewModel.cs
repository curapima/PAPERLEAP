using System.Windows.Media.Imaging;
using ComicAgain.Domain;

namespace ComicAgain.ViewModels;

public sealed class PageSlotViewModel : ObservableObject
{
    private BitmapSource? _image;
    private double _displayWidth = 480;
    private double _displayHeight = 680;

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
