using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace PAPERLEAP.Controls;

public partial class LibraryBackdrop : UserControl
{
    private BitmapSource? _requested;
    private BitmapSource? _displayed;
    private ScreenSize _displayedSize;
    private CancellationTokenSource? _work;
    private TaskCompletionSource? _fade;
    private int _previewVersion;
    private bool _pinned;

    public LibraryBackdrop()
    {
        InitializeComponent();
        SizeChanged += (_, _) => RefreshSize();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshSize();
    }

    private ScreenSize RasterSize => ScreenSize.FromView(ActualWidth, ActualHeight, VisualTreeHelper.GetDpi(this).DpiScaleX);

    private void RefreshSize()
    {
        if (_requested is not null && ActualWidth > 0 && ActualHeight > 0)
            _ = RenderAsync(_requested, resizing: true);
    }

    private void CancelWork()
    {
        _work?.Cancel();
        _work?.Dispose();
        _work = null;
    }

    internal void Clear()
    {
        CancelWork();
        ++_previewVersion;
        _requested = _displayed = null;
        _pinned = false;
        Current.Background?.BeginAnimation(Brush.OpacityProperty, null);
        Previous.Background = Current.Background = null;
        _fade?.TrySetResult();
        _fade = null;
    }

    // Keep the last print visible while a folder or search result is loading.
    internal void BeginView()
    {
        CancelWork();
        _requested = null;
        _pinned = false;
        ++_previewVersion;
        if (_displayed is not null) _ = RenderAsync(null);
    }

    internal void Offer(BitmapSource? cover, bool preferred = false)
    {
        if (cover is null || _pinned || (_requested is not null && !preferred)) return;
        _pinned = preferred;
        _ = ShowAsync(cover);
    }

    internal async Task PreviewAsync(FrameworkElement card, BitmapSource? cover)
    {
        var version = ++_previewVersion;
        if (cover is null) return;
        await Task.Delay(150);
        if (version != _previewVersion || !card.IsVisible ||
            !(card.IsMouseOver || card.IsKeyboardFocusWithin)) return;
        _pinned = true;
        await ShowAsync(cover);
    }

    internal Task ShowAsync(BitmapSource cover)
    {
        if (ReferenceEquals(cover, _requested) || !cover.IsFrozen) return Task.CompletedTask;
        _requested = cover;
        return RenderAsync(cover);
    }

    private async Task RenderAsync(BitmapSource? cover, bool resizing = false)
    {
        CancelWork();
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        _work = new CancellationTokenSource();
        var token = _work.Token;
        try
        {
            if (cover is null) await Task.Delay(450, token);
            else if (resizing) await Task.Delay(140, token);

            // Don't cut a live blend short. Only the newest request may start the next one.
            if (_fade is not null) await _fade.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var size = RasterSize;
            var sameCover = ReferenceEquals(cover, _displayed);
            if (sameCover && (cover is null || size == _displayedSize)) return;
            var image = cover is null ? null :
                await Task.Run(() => CoverHalftone.Render(cover, size, token), token);
            token.ThrowIfCancellationRequested();
            _displayed = cover;
            _displayedSize = size;
            Present(image, animate: !sameCover && IsVisible &&
                SystemParameters.ClientAreaAnimation && RenderCapability.Tier != 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                   NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested) BeginView();
        }
    }

    private void Present(BitmapSource? image, bool animate)
    {
        var previous = Current.Background;
        Current.Background = image is null ? null : new ImageBrush(image);
        if (!animate) return;

        // Fade an opaque print over the old one, so their total opacity stays constant.
        Previous.Background = previous;
        var incoming = Current.Background ??= Background.Clone();
        var completion = _fade = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(340))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (_fade != completion) return;
            incoming.BeginAnimation(Brush.OpacityProperty, null);
            Previous.Background = null;
            if (image is null) Current.Background = null;
            _fade = null;
            completion.TrySetResult();
        };
        incoming.BeginAnimation(Brush.OpacityProperty, fade);
    }
}
