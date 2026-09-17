using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using PAPERLEAP.Domain;
using PAPERLEAP.Online;
using PAPERLEAP.Library;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.ViewModels;
using Microsoft.Win32;

namespace PAPERLEAP;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private readonly ReaderViewModel _viewModel = new();
    private readonly DispatcherTimer _layoutDebounce;
    private bool _updatingSlider;
    private bool _immediateLayoutPending;
    private int _animationVersion;
    private int _layoutRequestVersion;
    private bool _layoutPassRunning;
    private bool _initialPreviewPending;
    private bool _isFullScreen;
    private WindowChrome? _windowChrome;
    private WindowStyle _windowStyleBeforeFullScreen;
    private ResizeMode _resizeModeBeforeFullScreen;
    private WindowState _windowStateBeforeFullScreen;
    private GridLength _toolbarHeightBeforeFullScreen;
    private GridLength _statusHeightBeforeFullScreen;
    private bool _isReaderChromeVisible;
    private int _readerChromeAnimationVersion;
    private readonly LibraryService _libraryService = new();
    private readonly List<string> _libraryRoots = [];
    private CancellationTokenSource _libraryLoadCancellation = new();
    private string? _currentLibraryPath;
    private string[] _playbackQueue = [];
    private int _playbackIndex = -1;
    private bool _isSwitchingBook;
    private double _libraryScrollStart;
    private double _libraryScrollTarget;
    private DateTime _libraryScrollStartedAt;
    private TimeSpan _libraryScrollDuration;
    private bool _isLibraryScrollAnimating;
    private long _lastWheelPageTurnAt;
    private int _lastWheelPageTurnDirection;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(WindowMessageHook);
        };
        DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.VisiblePages.CollectionChanged += (_, _) => ScheduleLayout();
        _layoutDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _layoutDebounce.Tick += async (_, _) =>
        {
            _layoutDebounce.Stop();
            await ProcessLayoutRequestsAsync();
        };
        InitializeShelf();
        _historySaveTimer.Tick += (_, _) => SaveLocalHistory();

        Loaded += async (_, _) =>
        {
            _libraryRoots.AddRange(_libraryService.LoadRoots());
            var path = Environment.GetCommandLineArgs().Skip(1)
                .FirstOrDefault(path => File.Exists(path) || Directory.Exists(path));
            if (path is not null)
            {
                if (ComicDocumentFactory.CanOpen(path)) await OpenFileAsync(path);
                else if (Directory.Exists(path)) await AddLibraryAsync(path);
                else await OpenFileAsync(path);
            }
            else
            {
                await ShowLibraryRootAsync();
            }
        };
    }

    private async Task OpenFileAsync(
        string filePath,
        IReadOnlyList<string>? playbackQueue = null,
        int? initialPage = null)
    {
        _shelfOpenCancellation?.Cancel();
        if (!ComicDocumentFactory.CanOpen(filePath))
        {
            MessageBox.Show(this, "支持 PDF、常见图片、图片文件夹以及 ZIP/CBZ/7Z 漫画包。",
                "不支持的格式", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            SaveLocalHistory();
            await FlushOnlineProgressAsync();
            _suppressProgress = true;
            try
            {
                await _viewModel.OpenAsync(filePath);
                _onlineSelection = null;
                _localBookPath = Path.GetFullPath(filePath);
            }
            finally { _suppressProgress = false; }
            SetPlaybackQueue(filePath, playbackQueue);
            _viewModel.GoToPage(initialPage ?? _readingHistory.Find(filePath)?.PageIndex ?? 0);
            RecordLocalProgress();
            ShowReader();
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
            MessageBox.Show(this, exception.Message, "无法打开漫画", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetPlaybackQueue(string filePath, IReadOnlyList<string>? queue)
    {
        var parent = Directory.Exists(filePath)
            ? Directory.GetParent(Path.GetFullPath(filePath))?.FullName
            : Path.GetDirectoryName(filePath);
        _playbackQueue = (queue ?? (parent is null ? [filePath] : _libraryService.GetBooks(parent))).ToArray();
        if (_playbackQueue.Length == 0) _playbackQueue = [filePath];
        _playbackIndex = Array.FindIndex(_playbackQueue,
            path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));
        if (_playbackIndex < 0)
        {
            _playbackQueue = [filePath];
            _playbackIndex = 0;
        }
    }

    private void ShowReader()
    {
        HideOnlineBrowser();
        _libraryLoadCancellation.Cancel();
        ToolbarRow.Height = new GridLength(_isFullScreen ? 0 : 98);
        LibraryButton.Content = "← 返回书库";
        OnlineChaptersButton.Visibility = _onlineSelection is not null ? Visibility.Visible : Visibility.Collapsed;
        LibrarySurface.Visibility = Visibility.Collapsed;
        ReaderSurface.Visibility = Visibility.Visible;
        StatusBar.Visibility = Visibility.Visible;
        StatusRow.Height = new GridLength(_isFullScreen ? 0 : 42);
        ReaderModeOptions.Visibility = Visibility.Visible;
        RightToLeftOption.Visibility = Visibility.Visible;
        KeepCoverOption.Visibility = Visibility.Visible;
        ReaderToolbarRight.Visibility = Visibility.Visible;
    }

    private void ShowLibraryChrome()
    {
        HideOnlineBrowser();
        if (_isFullScreen) ToggleFullScreen();
        FinishSlideAnimation();
        ToolbarRow.Height = new GridLength(52);
        LibraryButton.Content = "书库首页";
        OnlineChaptersButton.Visibility = Visibility.Collapsed;
        LibrarySurface.Visibility = Visibility.Visible;
        ReaderSurface.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Collapsed;
        StatusRow.Height = new GridLength(0);
        ReaderModeOptions.Visibility = Visibility.Collapsed;
        RightToLeftOption.Visibility = Visibility.Collapsed;
        KeepCoverOption.Visibility = Visibility.Collapsed;
        ReaderToolbarRight.Visibility = Visibility.Collapsed;
    }

    private async Task ShowLibraryRootAsync()
    {
        _shelfOpenCancellation?.Cancel();
        _currentLibraryPath = null;
        ShowLibraryChrome();
        LibraryTitle.Text = "书库";
        LibraryPath.Text = "支持 PDF、图片文件夹与 ZIP/CBZ/7Z 漫画包";
        LibraryBackButton.Visibility = Visibility.Collapsed;
        RemoveLibraryButton.Visibility = Visibility.Collapsed;
        await RefreshShelfAsync();
        var items = await Task.Run(() => _libraryService.GetRootItems(_libraryRoots));
        await DisplayLibraryItemsAsync(items, "还没有书库",
            "添加一个本地书库后，就可以像文件管理器一样逐层进入。");
    }

    private async Task ShowFolderAsync(string folderPath)
    {
        _shelfOpenCancellation?.Cancel();
        if (!Directory.Exists(folderPath))
        {
            await ShowLibraryRootAsync();
            return;
        }

        _currentLibraryPath = Path.GetFullPath(folderPath);
        ++_shelfDisplayVersion;
        RecentReadingSection.Visibility = OnlineShelfSection.Visibility = LocalLibraryHeading.Visibility = Visibility.Collapsed;
        ShowLibraryChrome();
        LibraryTitle.Text = new DirectoryInfo(folderPath).Name;
        LibraryPath.Text = folderPath;
        LibraryBackButton.Visibility = Visibility.Visible;
        RemoveLibraryButton.Visibility = _libraryRoots.Any(root =>
            string.Equals(Path.GetFullPath(root), _currentLibraryPath, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible
            : Visibility.Collapsed;
        var items = await Task.Run(() => _libraryService.GetFolderItems(folderPath));
        await DisplayLibraryItemsAsync(items, "这个文件夹是空的",
            "这里没有子文件夹或受支持的漫画。");
    }

    private async Task DisplayLibraryItemsAsync(
        LibraryItemViewModel[] items,
        string emptyTitle,
        string emptyDescription)
    {
        _libraryLoadCancellation.Cancel();
        _libraryLoadCancellation.Dispose();
        _libraryLoadCancellation = new CancellationTokenSource();
        var cancellationToken = _libraryLoadCancellation.Token;
        StopLibraryScrollAnimation();
        LibraryScrollViewer.ScrollToTop();
        var lastBook = _currentLibraryPath is null ? null :
            _readingHistory.LatestBook(items.Where(item => item.IsBook).Select(item => item.FullPath));
        foreach (var item in items)
        {
            item.Progress = item.IsBook ? _readingHistory.Find(item.FullPath) : null;
            item.IsLastRead = item.IsBook && string.Equals(item.FullPath, lastBook, StringComparison.OrdinalIgnoreCase);
        }
        LibraryItems.ItemsSource = items;
        LibraryEmptyTitle.Text = emptyTitle;
        LibraryEmptyDescription.Text = emptyDescription;
        LibraryEmptyState.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var folderCount = items.Count(item => item.IsFolder);
        var bookCount = items.Length - folderCount;
        LibraryMeta.Text = string.Join(" · ", new string?[]
        {
            folderCount > 0 ? $"{folderCount} 个文件夹" : null,
            bookCount > 0 ? $"{bookCount} 本书" : null
        }.Where(part => part is not null));
        LibraryMetaBorder.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        // The same ScrollViewer is reused while navigating between folders.
        // Reset again after the new item layout is measured so the previous
        // folder's vertical offset cannot carry over to this one.
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (cancellationToken.IsCancellationRequested) return;
        LibraryScrollViewer.ScrollToTop();
        var resumeItem = items.FirstOrDefault(item => item.IsLastRead);
        if (resumeItem is not null && LibraryItems.ItemContainerGenerator.ContainerFromItem(resumeItem) is FrameworkElement container)
            container.BringIntoView();

        try
        {
            const int coverBatchSize = 12;
            for (var batchStart = 0; batchStart < items.Length; batchStart += coverBatchSize)
            {
                var batchEnd = Math.Min(batchStart + coverBatchSize, items.Length);
                var nextItem = batchStart - 1;
                var workerCount = Math.Min(2, batchEnd - batchStart);
                var workers = Enumerable.Range(0, workerCount).Select(async _ =>
                {
                    while (true)
                    {
                        var index = Interlocked.Increment(ref nextItem);
                        if (index >= batchEnd) return;
                        await _libraryService.PopulateCoversAsync(items[index], cancellationToken);
                    }
                });
                await Task.WhenAll(workers);

                // Let scrolling, hover animation and navigation win over the next batch.
                if (batchEnd < items.Length)
                {
                    await Task.Delay(40, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task AddLibraryAsync(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        if (!_libraryRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
        {
            _libraryRoots.Add(fullPath);
            _libraryService.SaveRoots(_libraryRoots);
        }
        await ShowFolderAsync(fullPath);
    }

    private async Task ApplyLayoutAndRenderAsync(int? maximumRenderWidth = null)
    {
        if (!_viewModel.HasDocument || _viewModel.VisiblePages.Count == 0)
        {
            return;
        }

        var settings = GetLayoutSettings();
        var renderWidths = ApplyPageGeometry(settings, maximumRenderWidth);

        try
        {
            if (await _viewModel.RenderVisibleAsync(renderWidths, _viewModel.BeginRenderPass(), settings))
            {
                // Real dimensions may differ from the snapshot placeholder. Correct the
                // layout without inserting another resize debounce before the next pass.
                _layoutRequestVersion++;
                _immediateLayoutPending = true;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer navigation, resize, or zoom request superseded this render pass.
        }
        catch (Exception exception)
        {
            _viewModel.ReportStatus($"页面加载失败：{exception.Message} · 按 F5 重试");
        }
    }

    private PageLayoutSettings GetLayoutSettings() => new(
        Math.Max(320, ReaderScrollViewer.ViewportWidth - 56),
        Math.Max(320, ReaderScrollViewer.ViewportHeight - 56),
        _viewModel.FitMode, _viewModel.Zoom, VisualTreeHelper.GetDpi(this).DpiScaleX);

    private Dictionary<PageSlotViewModel, int> ApplyPageGeometry(
        PageLayoutSettings settings, int? maximumRenderWidth = null)
    {
        var pages = _viewModel.VisiblePages.ToArray();
        var layout = settings.Calculate(pages.Select(page => page.PageSize).ToArray(), maximumRenderWidth);
        var widths = new Dictionary<PageSlotViewModel, int>();
        for (var i = 0; i < pages.Length; i++)
        {
            pages[i].DisplayWidth = layout[i].Width;
            pages[i].DisplayHeight = layout[i].Height;
            widths[pages[i]] = layout[i].PixelWidth;
        }
        return widths;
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
        try
        {
            while (true)
            {
                _layoutDebounce.Stop();
                _immediateLayoutPending = false;
                var passVersion = _layoutRequestVersion;
                var isInitialPreview = _initialPreviewPending;
                _initialPreviewPending = false;
                // First paint uses a small bitmap, followed by a full-DPI upgrade.
                await ApplyLayoutAndRenderAsync(isInitialPreview ? 768 : null);
                if (!isInitialPreview && passVersion == _layoutRequestVersion) return;
                if (!_immediateLayoutPending)
                {
                    QueueLayoutPass();
                    return;
                }
                // Keep the single layout owner while allowing another key to replace
                // the requested spread. No recursive chain accumulates during key repeat.
                await Dispatcher.Yield(DispatcherPriority.Input);
            }
        }
        finally
        {
            _layoutPassRunning = false;
        }
    }

    private async void Navigate(bool next)
    {
        if (!_viewModel.HasDocument || _isSwitchingBook ||
            ReaderSurface.Visibility != Visibility.Visible)
        {
            return;
        }

        FinishSlideAnimation();
        var previousPage = _viewModel.CurrentPage;
        var outgoingPages = _viewModel.VisiblePages.ToArray();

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
            await SwitchBookAsync(next ? 1 : -1);
            return;
        }

        SyncSlider();
        // Navigation acknowledges the key immediately, even if the new image is
        // still downloading. Only resize/zoom uses the 90ms layout debounce.
        ApplyPageGeometry(GetLayoutSettings());
        StartSlideAnimation(next, outgoingPages);
        _layoutRequestVersion++;
        _immediateLayoutPending = true;
        _layoutDebounce.Stop();
        await ProcessLayoutRequestsAsync();
    }

    private async Task SwitchBookAsync(int offset)
    {
        if (_onlineSelection is not null)
        {
            await SwitchOnlineChapterAsync(offset);
            return;
        }
        var nextIndex = _playbackIndex + offset;
        if ((uint)nextIndex >= (uint)_playbackQueue.Length) return;

        _isSwitchingBook = true;
        try
        {
            var nextPath = _playbackQueue[nextIndex];
            await OpenFileAsync(
                nextPath,
                _playbackQueue,
                offset < 0 ? int.MaxValue : 0);
        }
        finally
        {
            _isSwitchingBook = false;
        }
    }

    private void StartSlideAnimation(bool forward, PageSlotViewModel[] outgoingPages)
    {
        var version = ++_animationVersion;
        var distance = Math.Max(
            (ReaderScrollViewer.ViewportWidth + CurrentPages.ActualWidth) / 2 + 16,
            480);
        var enterFromLeft = forward == _viewModel.RightToLeft;
        var incomingStart = enterFromLeft ? -distance : distance;
        var duration = new Duration(TimeSpan.FromMilliseconds(190));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Animate the incoming spread immediately. Cached pages appear at once;
        // uncached pages show their loading state and fill independently.
        OutgoingPages.ItemsSource = outgoingPages;
        OutgoingPages.Visibility = Visibility.Visible;
        OutgoingPages.Opacity = 1;
        OutgoingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        OutgoingTransform.X = 0;
        OutgoingTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, -incomingStart, duration) { EasingFunction = easing },
            HandoffBehavior.SnapshotAndReplace);

        CurrentPages.Opacity = 1;
        CurrentTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CurrentTransform.X = incomingStart;

        var incomingAnimation = new DoubleAnimation(incomingStart, 0, duration) { EasingFunction = easing };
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
            if (e.PropertyName == nameof(ReaderViewModel.CurrentPage)) RecordLocalProgress();
        }
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "支持的漫画|*.pdf;*.zip;*.cbz;*.7z;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|" +
                     "PDF 漫画 (*.pdf)|*.pdf|压缩包漫画 (*.zip;*.cbz;*.7z)|*.zip;*.cbz;*.7z|" +
                     "图片 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff|" +
                     "所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            _ = OpenFileAsync(dialog.FileName);
        }
    }

    private async void LibraryButton_Click(object sender, RoutedEventArgs e)
    {
        await FlushOnlineProgressAsync();
        if (_returnToOnlineBrowser && ReaderSurface.Visibility == Visibility.Visible && _onlineSelection is not null &&
            OnlineSurface.Content is OnlineLibraryView browser)
        {
            ShowOnlineBrowser(browser);
            return;
        }
        if (LibrarySurface.Visibility == Visibility.Visible || _currentLibraryPath is null)
        {
            await ShowLibraryRootAsync();
        }
        else
        {
            await ShowFolderAsync(_currentLibraryPath);
        }
    }

    private async void AddLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择书库文件夹",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) await AddLibraryAsync(dialog.FolderName);
    }

    private async void LibraryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { DataContext: LibraryItemViewModel item }) return;
        if (item.IsFolder)
        {
            await ShowFolderAsync(item.FullPath);
            return;
        }

        var parent = Directory.Exists(item.FullPath)
            ? Directory.GetParent(Path.GetFullPath(item.FullPath))?.FullName
            : Path.GetDirectoryName(item.FullPath);
        var queue = parent is null ? null : _libraryService.GetBooks(parent);
        await OpenFileAsync(item.FullPath, queue);
    }

    private async void LibraryBackButton_Click(object sender, RoutedEventArgs e) =>
        await NavigateLibraryBackAsync();

    private async Task NavigateLibraryBackAsync()
    {
        if (_currentLibraryPath is null)
        {
            await ShowLibraryRootAsync();
            return;
        }

        var root = _libraryRoots
            .Where(candidate => IsInsideOrEqual(_currentLibraryPath, candidate))
            .OrderByDescending(candidate => candidate.Length)
            .FirstOrDefault();
        if (root is null || string.Equals(
                Path.GetFullPath(root), _currentLibraryPath, StringComparison.OrdinalIgnoreCase))
        {
            await ShowLibraryRootAsync();
            return;
        }

        var parent = Directory.GetParent(_currentLibraryPath)?.FullName;
        if (parent is null || !IsInsideOrEqual(parent, root)) await ShowLibraryRootAsync();
        else await ShowFolderAsync(parent);
    }

    private async void RemoveLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentLibraryPath is null) return;
        var root = _libraryRoots.FirstOrDefault(path => string.Equals(
            Path.GetFullPath(path), _currentLibraryPath, StringComparison.OrdinalIgnoreCase));
        if (root is null) return;
        var answer = MessageBox.Show(this,
            $"从书库列表移除“{new DirectoryInfo(root).Name}”？\n不会删除磁盘上的任何文件。",
            "移除书库", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _libraryRoots.RemoveAll(path => string.Equals(path, root, StringComparison.OrdinalIgnoreCase));
        _libraryService.SaveRoots(_libraryRoots);
        await ShowLibraryRootAsync();
    }

    private static bool IsInsideOrEqual(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative == "." || (!relative.StartsWith(".." + Path.DirectorySeparatorChar) &&
                                   !Path.IsPathRooted(relative));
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

    private void LayoutOption_Click(object sender, RoutedEventArgs e)
    {
        FinishSlideAnimation();
        ScheduleLayout();
    }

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

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (!IsInitialized || _isFullScreen)
        {
            return;
        }

        // Several surfaces share the same grid rows. A transition from the library or
        // F11 mode can leave the status row collapsed; normal maximization must always
        // restore the reader's persistent progress bar.
        if (ReaderSurface.Visibility == Visibility.Visible)
        {
            StatusBar.Visibility = Visibility.Visible;
            StatusRow.Height = new GridLength(42);
        }
    }

    private IntPtr WindowMessageHook(
        IntPtr windowHandle,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message != WmGetMinMaxInfo || _isFullScreen)
        {
            return IntPtr.Zero;
        }

        var monitorHandle = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);
        if (monitorHandle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitorHandle, ref monitorInfo))
        {
            return IntPtr.Zero;
        }

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var workArea = monitorInfo.WorkArea;
        var monitorArea = monitorInfo.MonitorArea;

        // Borderless WindowChrome windows otherwise maximize to the full monitor,
        // which puts the persistent progress bar behind the Windows taskbar.
        minMaxInfo.MaxPosition.X = Math.Abs(workArea.Left - monitorArea.Left);
        minMaxInfo.MaxPosition.Y = Math.Abs(workArea.Top - monitorArea.Top);
        minMaxInfo.MaxSize.X = Math.Abs(workArea.Right - workArea.Left);
        minMaxInfo.MaxSize.Y = Math.Abs(workArea.Bottom - workArea.Top);

        Marshal.StructureToPtr(minMaxInfo, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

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
            _isFullScreen = true;

            // WindowChrome 会把最大化限制在工作区内（任务栏仍可见）。
            // 进入全屏时先卸下它，恢复 WindowStyle.None 覆盖整个屏幕的旧行为。
            _windowChrome ??= WindowChrome.GetWindowChrome(this);
            WindowChrome.SetWindowChrome(this, null);

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ToolbarRow.Height = new GridLength(0);
            StatusRow.Height = new GridLength(0);
            // Reuse the existing controls above the reader without resizing the page viewport.
            Grid.SetRowSpan(TopToolbar, 3);
            TitleBar.Visibility = Visibility.Collapsed;
            TitleBarRow.Height = new GridLength(0);
            FullScreenButton.ToolTip = "退出全屏（F11 / Esc）";
            WindowState = WindowState.Maximized;
            SetReaderChromeVisible(false, immediate: true);
            return;
        }

        SetReaderChromeVisible(false, immediate: true);
        Grid.SetRowSpan(TopToolbar, 1);
        TopToolbar.Visibility = Visibility.Visible;
        TopToolbar.Opacity = 1;
        TopToolbar.IsHitTestVisible = true;
        TopToolbarTransform.Y = 0;
        TitleBar.Visibility = Visibility.Visible;
        TitleBarRow.Height = new GridLength(52);
        FullScreenButton.ToolTip = "进入全屏（F11）";
        WindowState = WindowState.Normal;
        WindowStyle = _windowStyleBeforeFullScreen;
        ResizeMode = _resizeModeBeforeFullScreen;
        if (_windowChrome is not null)
        {
            WindowChrome.SetWindowChrome(this, _windowChrome);
        }
        ToolbarRow.Height = _toolbarHeightBeforeFullScreen;
        StatusRow.Height = _statusHeightBeforeFullScreen;
        _isFullScreen = false;
        WindowState = _windowStateBeforeFullScreen;
    }

    private void ReaderSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.HasDocument || FullscreenProgressPanel.IsMouseOver ||
            IsReaderControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var position = e.GetPosition(ReaderScrollViewer);
        if (position.X < 0 || position.Y < 0 ||
            position.X >= ReaderScrollViewer.ViewportWidth ||
            position.Y >= ReaderScrollViewer.ViewportHeight) return;

        HandleReaderClick(position.X / ReaderScrollViewer.ViewportWidth);
        e.Handled = true;
    }

    private void HandleReaderClick(double horizontalPosition)
    {
        if (_isFullScreen && horizontalPosition >= 0.35 && horizontalPosition <= 0.65)
            SetReaderChromeVisible(!_isReaderChromeVisible);
        else
            NavigateSide(left: horizontalPosition < 0.5);
    }

    private void NavigateSide(bool left) => Navigate(next: left == _viewModel.RightToLeft);

    private static bool IsReaderControl(DependencyObject? source)
    {
        for (var current = source; current is not null;
             current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase or
                System.Windows.Controls.Primitives.RangeBase or System.Windows.Controls.Primitives.TextBoxBase or ComboBox)
                return true;
        }
        return false;
    }

    private void SetReaderChromeVisible(bool visible, bool immediate = false)
    {
        // 浮条高度 56 + 底部边距 24，隐藏时整体沉到 80px 之下
        const double hiddenOffset = 80;
        _isReaderChromeVisible = visible;
        var version = ++_readerChromeAnimationVersion;

        ReaderChromeDim.BeginAnimation(OpacityProperty, null);
        FullscreenProgressPanel.BeginAnimation(OpacityProperty, null);
        FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, null);
        TopToolbar.BeginAnimation(OpacityProperty, null);
        TopToolbarTransform.BeginAnimation(TranslateTransform.YProperty, null);
        TopToolbar.IsHitTestVisible = visible;

        if (immediate)
        {
            ReaderChromeDim.Opacity = 0;
            FullscreenProgressPanel.Opacity = 0;
            FullscreenProgressTransform.Y = hiddenOffset;
            FullscreenProgressPanel.Visibility = Visibility.Collapsed;
            TopToolbar.Opacity = 0;
            TopToolbarTransform.Y = -46;
            TopToolbar.Visibility = Visibility.Collapsed;
            return;
        }

        if (visible)
        {
            FullscreenProgressPanel.Visibility = Visibility.Visible;
            ReaderChromeDim.Opacity = 1;
            FullscreenProgressPanel.Opacity = 1;
            FullscreenProgressTransform.Y = 0;
            TopToolbar.Visibility = Visibility.Visible;
            TopToolbar.Opacity = 1;
            TopToolbarTransform.Y = 0;

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            var rise = new DoubleAnimation(hiddenOffset, 0, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };

            ReaderChromeDim.BeginAnimation(OpacityProperty, fade);
            FullscreenProgressPanel.BeginAnimation(OpacityProperty, fade);
            FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, rise);
            TopToolbar.BeginAnimation(OpacityProperty, fade);
            TopToolbarTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-46, 0, rise.Duration)
                {
                    EasingFunction = rise.EasingFunction,
                    FillBehavior = FillBehavior.Stop
                });
            return;
        }

        ReaderChromeDim.Opacity = 0;
        FullscreenProgressPanel.Opacity = 0;
        FullscreenProgressTransform.Y = hiddenOffset;
        TopToolbar.Opacity = 0;
        TopToolbarTransform.Y = -46;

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
        var drop = new DoubleAnimation(0, hiddenOffset, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        drop.Completed += (_, _) =>
        {
            if (version == _readerChromeAnimationVersion && !_isReaderChromeVisible)
            {
                FullscreenProgressPanel.Visibility = Visibility.Collapsed;
                TopToolbar.Visibility = Visibility.Collapsed;
            }
        };

        ReaderChromeDim.BeginAnimation(OpacityProperty, dimOut);
        FullscreenProgressPanel.BeginAnimation(OpacityProperty, panelOut);
        FullscreenProgressTransform.BeginAnimation(TranslateTransform.YProperty, drop);
        TopToolbar.BeginAnimation(OpacityProperty, panelOut);
        TopToolbarTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, -46, drop.Duration)
            {
                EasingFunction = drop.EasingFunction,
                FillBehavior = FillBehavior.Stop
            });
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
        if (OnlineSurface.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape && OnlineSurface.Content is OnlineLibraryView browser)
            {
                browser.GoBack();
                e.Handled = true;
            }
            // Search typing and chapter navigation belong to the embedded library, never the hidden reader.
            return;
        }
        if (LibrarySurface.Visibility == Visibility.Visible &&
            e.Key is Key.Escape or Key.Back)
        {
            _ = NavigateLibraryBackAsync();
            e.Handled = true;
            return;
        }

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

        if (IsReaderControl(e.OriginalSource as DependencyObject)) return;

        switch (e.Key)
        {
            case Key.F5 when _viewModel.HasDocument:
                ScheduleLayout();
                e.Handled = true;
                break;
            case Key.Left:
            case Key.Right:
                NavigateSide(left: e.Key == Key.Left);
                e.Handled = true;
                break;
            case Key.Space:
                Navigate(next: !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                break;
            case Key.PageDown:
                Navigate(next: true);
                e.Handled = true;
                break;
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

    private void ReaderScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewModel.HasDocument || ReaderSurface.Visibility != Visibility.Visible ||
            Keyboard.Modifiers != ModifierKeys.None || e.Delta == 0 ||
            IsReaderControl(e.OriginalSource as DependencyObject)) return;

        // Consume the wheel even during the cooldown so it cannot also scroll the page.
        e.Handled = true;
        if (_isSwitchingBook) return;
        var direction = Math.Sign(e.Delta);
        var now = Environment.TickCount64;
        if (direction == _lastWheelPageTurnDirection && now - _lastWheelPageTurnAt < 190)
            return;

        _lastWheelPageTurnAt = now;
        _lastWheelPageTurnDirection = direction;
        Navigate(next: e.Delta < 0);
    }

    private void LibraryScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ||
            LibraryScrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        const double speedMultiplier = 1.8;
        var current = LibraryScrollViewer.VerticalOffset;
        var baseTarget = _isLibraryScrollAnimating ? _libraryScrollTarget : current;
        var target = Math.Clamp(
            baseTarget - e.Delta * speedMultiplier,
            0,
            LibraryScrollViewer.ScrollableHeight);
        if (Math.Abs(target - current) < 0.5)
        {
            return;
        }

        _libraryScrollStart = current;
        _libraryScrollTarget = target;
        _libraryScrollStartedAt = DateTime.UtcNow;
        var distance = Math.Abs(target - current);
        _libraryScrollDuration = TimeSpan.FromMilliseconds(
            Math.Clamp(135 + distance * 0.18, 150, 260));

        if (!_isLibraryScrollAnimating)
        {
            _isLibraryScrollAnimating = true;
            CompositionTarget.Rendering += AnimateLibraryScroll;
        }

        e.Handled = true;
    }

    private void AnimateLibraryScroll(object? sender, EventArgs e)
    {
        var progress = Math.Clamp(
            (DateTime.UtcNow - _libraryScrollStartedAt).TotalMilliseconds /
            _libraryScrollDuration.TotalMilliseconds,
            0,
            1);
        var eased = 1 - Math.Pow(1 - progress, 3);
        var offset = _libraryScrollStart +
                     (_libraryScrollTarget - _libraryScrollStart) * eased;
        LibraryScrollViewer.ScrollToVerticalOffset(offset);

        if (progress >= 1)
        {
            StopLibraryScrollAnimation();
        }
    }

    private void StopLibraryScrollAnimation()
    {
        if (!_isLibraryScrollAnimating) return;
        CompositionTarget.Rendering -= AnimateLibraryScroll;
        _isLibraryScrollAnimating = false;
        _libraryScrollTarget = LibraryScrollViewer.VerticalOffset;
    }

    private void ReaderViewport_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleLayout();

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            if (Directory.Exists(files[0]) &&
                !ImageComicDocument.DirectoryContainsImages(files[0])) _ = AddLibraryAsync(files[0]);
            else _ = OpenFileAsync(files[0]);
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveLocalHistory();
        _onlineBrowser?.Suspend();
        _onlineDetailBrowser?.Suspend();
        _onlineCancellation.Cancel();
        _shelfSaveTimer.Stop();
        if (!_closeAfterShelfSave && _onlineSelection is not null)
        {
            e.Cancel = true;
            if (_shelfClosePending) return;
            _shelfClosePending = true;
            await FlushOnlineProgressAsync();
            _closeAfterShelfSave = true;
            Close();
            return;
        }
        _layoutDebounce.Stop();
        StopLibraryScrollAnimation();
        FinishSlideAnimation();
        _libraryLoadCancellation.Cancel();
        _libraryLoadCancellation.Dispose();
        _viewModel.Dispose();
        _onlineCache?.Dispose();
        _sourceCatalog?.Dispose();
    }
}
