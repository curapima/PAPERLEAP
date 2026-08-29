using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ComicAgain.Domain;
using ComicAgain.ViewModels;
using Microsoft.Win32;

namespace ComicAgain;

public partial class MainWindow : Window
{
    private readonly ReaderViewModel _viewModel = new();
    private readonly DispatcherTimer _layoutDebounce;
    private bool _updatingSlider;
    private bool? _pendingSlideForward;
    private int _animationVersion;
    private int _layoutRequestVersion;
    private bool _layoutPassRunning;
    private bool _initialPreviewPending;
    private bool _isFullScreen;
    private WindowStyle _windowStyleBeforeFullScreen;
    private ResizeMode _resizeModeBeforeFullScreen;
    private WindowState _windowStateBeforeFullScreen;
    private GridLength _toolbarHeightBeforeFullScreen;
    private GridLength _statusHeightBeforeFullScreen;
    private bool _isReaderChromeVisible;
    private int _readerChromeAnimationVersion;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.VisiblePages.CollectionChanged += (_, _) => ScheduleLayout();
        _layoutDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _layoutDebounce.Tick += async (_, _) =>
        {
            _layoutDebounce.Stop();
            await ProcessLayoutRequestsAsync();
        };

        Loaded += async (_, _) =>
        {
            var path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(File.Exists);
            if (path is not null)
            {
                await OpenFileAsync(path);
            }
        };
    }

    private async Task OpenFileAsync(string filePath)
    {
        if (!string.Equals(Path.GetExtension(filePath), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "当前内核版本先支持 PDF。", "不支持的格式", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _viewModel.OpenAsync(filePath);
            EmptyState.Visibility = Visibility.Collapsed;
            SyncSlider();
            _initialPreviewPending = true;
            _layoutRequestVersion++;
            _layoutDebounce.Stop();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            await ProcessLayoutRequestsAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "无法打开 PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ApplyLayoutAndRenderAsync(int? maximumRenderWidth = null)
    {
        if (!_viewModel.HasDocument || _viewModel.VisiblePages.Count == 0)
        {
            return;
        }

        // ReaderHost (24px each side) and each page border (6px each side)
        // consume 60px. Keep another 20px of slack so DPI rounding cannot make
        // an Auto scrollbar appear for one layout pass and shift the whole spread.
        const double viewportSafetyPadding = 80;
        var availableWidth = Math.Max(320, ReaderScrollViewer.ViewportWidth - viewportSafetyPadding);
        var availableHeight = Math.Max(320, ReaderScrollViewer.ViewportHeight - viewportSafetyPadding);
        var pages = _viewModel.VisiblePages.ToArray();
        var gap = pages.Length > 1 ? 24d : 0;
        var totalAspect = pages.Sum(page => page.PageSize.AspectRatio);

        double baseHeight;
        switch (_viewModel.FitMode)
        {
            case FitMode.FitWidth:
                baseHeight = (availableWidth - gap) / totalAspect;
                break;
            case FitMode.ActualSize:
                baseHeight = pages.Max(page => page.PageSize.Height) * 96d / 72d;
                break;
            default:
                baseHeight = Math.Min(availableHeight, (availableWidth - gap) / totalAspect);
                break;
        }

        baseHeight *= _viewModel.Zoom;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var renderWidths = new Dictionary<PageSlotViewModel, int>();
        foreach (var page in pages)
        {
            var height = Math.Max(128, baseHeight);
            var width = Math.Max(128, height * page.PageSize.AspectRatio);
            page.DisplayHeight = height;
            page.DisplayWidth = width;
            var pixelWidth = (int)Math.Ceiling(width * dpi);
            renderWidths[page] = maximumRenderWidth is { } maximum
                ? Math.Min(pixelWidth, maximum)
                : pixelWidth;
        }

        try
        {
            await _viewModel.RenderVisibleAsync(renderWidths, _viewModel.BeginRenderPass());
        }
        catch (OperationCanceledException)
        {
            // A newer navigation, resize, or zoom request superseded this render pass.
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "页面渲染失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ScheduleLayout()
    {
        if (!IsLoaded)
        {
            return;
        }

        _layoutRequestVersion++;
        QueueLayoutPass();
    }

    private void QueueLayoutPass()
    {
        _layoutDebounce.Stop();
        _layoutDebounce.Start();
    }

    private async Task ProcessLayoutRequestsAsync()
    {
        if (_layoutPassRunning)
        {
            return;
        }

        _layoutPassRunning = true;
        var passVersion = _layoutRequestVersion;
        var isInitialPreview = _initialPreviewPending;
        _initialPreviewPending = false;
        try
        {
            // A small first bitmap reaches the compositor quickly. The next coalesced pass
            // upgrades it to the exact monitor DPI and replaces the same page slot image.
            await ApplyLayoutAndRenderAsync(isInitialPreview ? 768 : null);
        }
        finally
        {
            _layoutPassRunning = false;
        }

        if (isInitialPreview || passVersion != _layoutRequestVersion)
        {
            QueueLayoutPass();
            return;
        }

        if (_pendingSlideForward is { } forward)
        {
            _pendingSlideForward = null;
            StartSlideAnimation(forward);
        }

    }

    private void Navigate(bool next)
    {
        if (!_viewModel.HasDocument)
        {
            return;
        }

        FinishSlideAnimation();
        var outgoingPages = _viewModel.VisiblePages.ToArray();
        var previousPage = _viewModel.CurrentPage;

        // Freeze what the user is currently seeing before changing
        // VisiblePages. Rebuilding a spread can briefly recenter the bound
        // CurrentPages control (especially when switching between a single
        // cover and a two-page spread). If it is still visible, that layout
        // pass looks like a small jump immediately before the real animation.
        OutgoingPages.ItemsSource = outgoingPages;
        OutgoingPages.Opacity = 1;
        OutgoingPages.Visibility = Visibility.Visible;
        CurrentPages.Opacity = 0;

        if (next)
        {
            _viewModel.GoNext();
        }
        else
        {
            _viewModel.GoPrevious();
        }

        if (_viewModel.CurrentPage == previousPage)
        {
            FinishSlideAnimation();
            return;
        }

        _pendingSlideForward = next;
        SyncSlider();
        ScheduleLayout();
    }

    private void StartSlideAnimation(bool forward)
    {
        var version = ++_animationVersion;
        var distance = Math.Max(
            (ReaderScrollViewer.ViewportWidth + CurrentPages.ActualWidth) / 2 + 16,
            480);
        var enterFromLeft = forward == _viewModel.RightToLeft;
        var incomingStart = enterFromLeft ? -distance : distance;
        var duration = new Duration(TimeSpan.FromMilliseconds(190));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

        // The old spread remains still while the new one renders, then is
        // removed before the transition begins. Animating the old bitmap out
        // can leave a compositor ghost at the trailing (usually right) edge.
        // An incoming-only transition guarantees that no previous-page bitmap
        // is being drawn once movement starts.
        OutgoingPages.Visibility = Visibility.Collapsed;
        OutgoingPages.Opacity = 0;
        OutgoingPages.ItemsSource = null;
        OutgoingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        OutgoingTransform.X = 0;

        CurrentPages.Opacity = 1;
        CurrentTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CurrentTransform.X = incomingStart;

        var incomingAnimation = new DoubleAnimation(0, duration) { EasingFunction = easing };
        incomingAnimation.Completed += (_, _) =>
        {
            if (version != _animationVersion)
            {
                return;
            }

            FinishSlideAnimation();
        };

        CurrentTransform.BeginAnimation(
            TranslateTransform.XProperty,
            incomingAnimation,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void FinishSlideAnimation()
    {
        _animationVersion++;
        _pendingSlideForward = null;

        // Hide the outgoing visual before detaching its animation. Removing an
        // animation restores the base X value; doing that while the old spread
        // is still visible can produce a one-frame snap at the viewport edge.
        OutgoingPages.Visibility = Visibility.Collapsed;
        OutgoingPages.Opacity = 0;
        CurrentTransform.BeginAnimation(TranslateTransform.XProperty, null);
        OutgoingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CurrentTransform.X = 0;
        OutgoingTransform.X = 0;
        CurrentPages.Opacity = 1;
        OutgoingPages.ItemsSource = null;
    }

    private void ChangeZoom(double multiplier)
    {
        _viewModel.Zoom *= multiplier;
        ScheduleLayout();
    }

    private void SyncSlider()
    {
        _updatingSlider = true;
        var value = _viewModel.PageCount == 0 ? 1 : _viewModel.CurrentPage + 1;
        PageSlider.Value = value;
        OverlayPageSlider.Value = value;
        _updatingSlider = false;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReaderViewModel.CurrentPage) or nameof(ReaderViewModel.PageCount))
        {
            SyncSlider();
        }
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "PDF 漫画 (*.pdf)|*.pdf|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            _ = OpenFileAsync(dialog.FileName);
        }
    }

    private void SinglePageButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ReaderMode = ReaderMode.SinglePage;
        ScheduleLayout();
    }

    private void DoublePageButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ReaderMode = ReaderMode.DoublePage;
        ScheduleLayout();
    }

    private void LayoutOption_Click(object sender, RoutedEventArgs e) => ScheduleLayout();

    private void FitModeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _viewModel.FitMode = FitModeCombo.SelectedIndex switch
        {
            1 => FitMode.FitWidth,
            2 => FitMode.ActualSize,
            _ => FitMode.FitPage
        };
        _viewModel.Zoom = 1;
        ScheduleLayout();
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(1 / 1.15);

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(1.15);

    private void FullScreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _windowStyleBeforeFullScreen = WindowStyle;
            _resizeModeBeforeFullScreen = ResizeMode;
            _windowStateBeforeFullScreen = WindowState;
            _toolbarHeightBeforeFullScreen = ToolbarRow.Height;
            _statusHeightBeforeFullScreen = StatusRow.Height;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ToolbarRow.Height = new GridLength(0);
            StatusRow.Height = new GridLength(0);
            WindowState = WindowState.Maximized;
            _isFullScreen = true;
            SetReaderChromeVisible(false, immediate: true);
            return;
        }

        SetReaderChromeVisible(false, immediate: true);
        WindowState = WindowState.Normal;
        WindowStyle = _windowStyleBeforeFullScreen;
        ResizeMode = _resizeModeBeforeFullScreen;
        ToolbarRow.Height = _toolbarHeightBeforeFullScreen;
        StatusRow.Height = _statusHeightBeforeFullScreen;
        WindowState = _windowStateBeforeFullScreen;
        _isFullScreen = false;
    }

    private void ReaderSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isFullScreen || !_viewModel.HasDocument || FullscreenProgressPanel.IsMouseOver)
        {
            return;
        }

        SetReaderChromeVisible(!_isReaderChromeVisible);
        e.Handled = true;
    }

    private void SetReaderChromeVisible(bool visible, bool immediate = false)
    {
        _isReaderChromeVisible = visible;
        var version = ++_readerChromeAnimationVersion;

        ReaderChromeDim.BeginAnimation(OpacityProperty, null);
        FullscreenProgressPanel.BeginAnimation(OpacityProperty, null);
        FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, null);

        if (immediate)
        {
            ReaderChromeDim.Opacity = 0;
            FullscreenProgressPanel.Opacity = 0;
            FullscreenProgressTransform.Y = 86;
            FullscreenProgressPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (visible)
        {
            FullscreenProgressPanel.Visibility = Visibility.Visible;
            ReaderChromeDim.Opacity = 1;
            FullscreenProgressPanel.Opacity = 1;
            FullscreenProgressTransform.Y = 0;

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            var rise = new DoubleAnimation(86, 0, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };

            ReaderChromeDim.BeginAnimation(OpacityProperty, fade);
            FullscreenProgressPanel.BeginAnimation(OpacityProperty, fade);
            FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, rise);
            return;
        }

        ReaderChromeDim.Opacity = 0;
        FullscreenProgressPanel.Opacity = 0;
        FullscreenProgressTransform.Y = 86;

        var dimOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        var panelOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        var drop = new DoubleAnimation(0, 86, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        drop.Completed += (_, _) =>
        {
            if (version == _readerChromeAnimationVersion && !_isReaderChromeVisible)
            {
                FullscreenProgressPanel.Visibility = Visibility.Collapsed;
            }
        };

        ReaderChromeDim.BeginAnimation(OpacityProperty, dimOut);
        FullscreenProgressPanel.BeginAnimation(OpacityProperty, panelOut);
        FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, drop);
    }

    private void PageSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSlider || !IsLoaded || !_viewModel.HasDocument)
        {
            return;
        }

        _viewModel.GoToPage((int)Math.Round(e.NewValue) - 1);
        ScheduleLayout();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _isFullScreen)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
            case Key.Space:
            case Key.PageDown:
                Navigate(next: true);
                e.Handled = true;
                break;
            case Key.Right:
            case Key.PageUp:
                Navigate(next: false);
                e.Handled = true;
                break;
            case Key.O when Keyboard.Modifiers.HasFlag(ModifierKeys.Control):
                OpenButton_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Add:
            case Key.OemPlus:
                ChangeZoom(1.15);
                e.Handled = true;
                break;
            case Key.Subtract:
            case Key.OemMinus:
                ChangeZoom(1 / 1.15);
                e.Handled = true;
                break;
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            return;
        }

        ChangeZoom(e.Delta > 0 ? 1.12 : 1 / 1.12);
        e.Handled = true;
    }

    private void ReaderViewport_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleLayout();

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            _ = OpenFileAsync(files[0]);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _layoutDebounce.Stop();
        FinishSlideAnimation();
        _viewModel.Dispose();
    }
}
