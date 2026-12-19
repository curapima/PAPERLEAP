using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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

    private bool _aiWarningShown;
    private readonly ReaderViewModel _viewModel = new();
    private readonly DispatcherTimer _layoutDebounce;
    private bool _updatingSlider;
    private bool _suppressCollectionLayout;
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
    private LibraryItemViewModel[] _currentLibraryItems = [];
    private ScrollViewer? _activeLibraryScrollViewer;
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
        _viewModel.VisiblePages.CollectionChanged += (_, _) =>
        {
            if (!_suppressCollectionLayout) ScheduleLayout();
        };
        _layoutDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _layoutDebounce.Tick += async (_, _) =>
        {
            _layoutDebounce.Stop();
            await ProcessLayoutRequestsAsync();
        };
        InitializeShelf();
        InitializeInteractionHelpers();
        _historySaveTimer.Tick += async (_, _) => await SaveLocalHistoryAsync();

        Loaded += async (_, _) =>
        {
            LoadSavedPreferencesOnStartup();
            StartGamepadPolling();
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
            ShowToast("支持 PDF、常见图片、图片文件夹及 ZIP/CBZ/7Z 漫画包", 2600);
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
                CancelOnlineChapterPrefetch();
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
            ResetReaderScrollForTurn();
            _initialPreviewPending = true;
            _layoutRequestVersion++;
            _layoutDebounce.Stop();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            await ProcessLayoutRequestsAsync();
        }
        catch (Exception exception)
        {
            ShowToast($"无法打开漫画：{exception.Message}", 3200);
        }
    }

    private void SetPlaybackQueue(string filePath, IReadOnlyList<string>? queue)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (queue is { Count: > 0 })
        {
            ApplyPlaybackQueue(fullPath, queue.ToArray());
            return;
        }

        // Seed immediately without blocking the UI thread on directory scans, then fill siblings asynchronously.
        _playbackQueue = [fullPath];
        _playbackIndex = 0;
        UpdateQueueNavigationButtons();
        var parent = Directory.Exists(fullPath)
            ? Directory.GetParent(fullPath)?.FullName
            : Path.GetDirectoryName(fullPath);
        if (parent is null) return;

        _ = Task.Run(() => _libraryService.GetBooks(parent)).ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully && string.Equals(_localBookPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (string.Equals(_localBookPath, fullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyPlaybackQueue(fullPath, task.Result);
                    }
                });
            }
        }, TaskScheduler.Default);
    }

    private void ApplyPlaybackQueue(string fullPath, string[] books)
    {
        _playbackQueue = books.Length > 0 ? books : [fullPath];
        _playbackIndex = Array.FindIndex(_playbackQueue,
            path => string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase));
        if (_playbackIndex < 0)
        {
            _playbackQueue = [fullPath];
            _playbackIndex = 0;
        }
        UpdateQueueNavigationButtons();
    }

    private void ShowReader()
    {
        HideOnlineBrowser();
        _libraryLoadCancellation.Cancel();
        ++_shelfDisplayVersion;
        Backdrop.Clear();
        Backdrop.Visibility = Visibility.Collapsed;
        ToolbarRow.Height = new GridLength(_isFullScreen ? 0 : 98);
        LibraryButton.Content = "← 返回书库";
        OnlineChaptersButton.Visibility = _onlineSelection is not null ? Visibility.Visible : Visibility.Collapsed;
        LibrarySurface.Visibility = Visibility.Collapsed;
        ReaderSurface.Visibility = Visibility.Visible;
        StatusBar.Visibility = Visibility.Visible;
        StatusRow.Height = new GridLength(_isFullScreen ? 0 : 42);
        ReaderToolbar.Visibility = Visibility.Visible;
        UpdateNavigationChrome();
        UpdateQueueNavigationButtons();
        HideEdgeHoverCues();
        RestoreReaderFocus();
    }

    private void ShowLibraryChrome()
    {
        CancelOnlineChapterPrefetch();
        _viewModel.SuspendOnlineReading();
        HideOnlineBrowser();
        _libraryLoadCancellation.Cancel();
        _libraryLoadCancellation.Dispose();
        _libraryLoadCancellation = new CancellationTokenSource();
        ++_shelfDisplayVersion;
        Backdrop.BeginView();
        Backdrop.Visibility = Visibility.Visible;
        CloseReaderDrawer();
        CloseJumpPageOverlay();
        CloseShortcutsOverlay();
        HideEdgeHoverCues();
        StopPanInertia();
        if (_isFullScreen) ToggleFullScreen();
        FinishSlideAnimation();
        ToolbarRow.Height = new GridLength(52);
        LibraryButton.Content = "书库首页";
        OnlineChaptersButton.Visibility = Visibility.Collapsed;
        LibrarySurface.Visibility = Visibility.Visible;
        ReaderSurface.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Collapsed;
        StatusRow.Height = new GridLength(0);
        ReaderToolbar.Visibility = Visibility.Collapsed;
        UpdateNavigationChrome();
    }

    private async Task ShowLibraryRootAsync()
    {
        _shelfOpenCancellation?.Cancel();
        _currentLibraryPath = null;
        ShowLibraryChrome();
        var token = _libraryLoadCancellation.Token;
        LibraryTitle.Text = "书库";
        LibraryPath.Text = "支持 PDF、图片文件夹与 ZIP/CBZ/7Z 漫画包";
        UpdateBreadcrumbs(null);
        ResetFolderToolbarForRoot();
        LibraryBackButton.Visibility = Visibility.Collapsed;
        RemoveLibraryButton.Visibility = Visibility.Collapsed;
        await RefreshShelfAsync(enteringLibrary: true);
        if (token.IsCancellationRequested) return;
        var items = await Task.Run(() => _libraryService.GetRootItems(_libraryRoots));
        if (token.IsCancellationRequested) return;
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
        RecentReadingSection.Visibility = OnlineShelfSection.Visibility = LocalLibraryHeading.Visibility = Visibility.Collapsed;
        ShowLibraryChrome();
        var token = _libraryLoadCancellation.Token;
        LibraryTitle.Text = new DirectoryInfo(folderPath).Name;
        LibraryPath.Text = folderPath;
        UpdateBreadcrumbs(folderPath);
        LibraryBackButton.Visibility = Visibility.Visible;
        RemoveLibraryButton.Visibility = _libraryRoots.Any(root =>
            string.Equals(Path.GetFullPath(root), _currentLibraryPath, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible
            : Visibility.Collapsed;
        var items = await Task.Run(() => _libraryService.GetFolderItems(folderPath));
        if (token.IsCancellationRequested) return;
        await DisplayLibraryItemsAsync(items, "这个文件夹是空的",
            "这里没有子文件夹或受支持的漫画。");
    }

    private async Task DisplayLibraryItemsAsync(
        LibraryItemViewModel[] items,
        string emptyTitle,
        string emptyDescription)
    {
        var cancellationToken = _libraryLoadCancellation.Token;
        StopLibraryScrollAnimation();
        _currentLibraryItems = items;

        var useVirtualizedFolderView = _currentLibraryPath is not null && items.Length > 0;
        LibraryItemViewModel? resumeItem = null;
        DateTimeOffset latestReadAt = DateTimeOffset.MinValue;
        foreach (var item in items)
        {
            var progress = item.IsBook ? _readingHistory.Find(item.FullPath) : null;
            item.Progress = progress;
            item.IsLastRead = false;
            if (_currentLibraryPath is not null && progress is not null && progress.UpdatedAt > latestReadAt)
            {
                latestReadAt = progress.UpdatedAt;
                resumeItem = item;
            }
        }

        if (resumeItem is not null)
        {
            resumeItem.IsLastRead = true;
        }

        if (useVirtualizedFolderView)
        {
            ConfigureFolderToolbar(items, resumeItem);
            LibraryItems.ItemsSource = null;
            LibraryScrollViewer.Visibility = Visibility.Collapsed;
            FolderLibraryList.Visibility = Visibility.Visible;
            FolderLibraryList.ItemsSource = items;
            _activeLibraryScrollViewer = FindChildScrollViewer(FolderLibraryList) ?? LibraryScrollViewer;
        }
        else
        {
            ResetFolderToolbarForRoot();
            FolderLibraryList.ItemsSource = null;
            FolderLibraryList.Visibility = Visibility.Collapsed;
            LibraryScrollViewer.Visibility = Visibility.Visible;
            LibraryItems.ItemsSource = items;
            _activeLibraryScrollViewer = LibraryScrollViewer;
        }

        GetActiveLibraryScrollViewer().ScrollToTop();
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

        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (cancellationToken.IsCancellationRequested) return;
        _activeLibraryScrollViewer = useVirtualizedFolderView
            ? FindChildScrollViewer(FolderLibraryList) ?? LibraryScrollViewer
            : LibraryScrollViewer;
        GetActiveLibraryScrollViewer().ScrollToTop();
        if (resumeItem is not null)
        {
            if (useVirtualizedFolderView)
            {
                FolderLibraryList.ScrollIntoView(resumeItem);
            }
            else if (LibraryItems.ItemContainerGenerator.ContainerFromItem(resumeItem) is FrameworkElement container)
            {
                container.BringIntoView();
            }
        }

        try
        {
            var workerCount = Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 4, 8), items.Length);
            if (workerCount == 0) return;

            var resumeIndex = resumeItem is null ? 0 : Math.Max(0, Array.IndexOf(items, resumeItem));
            var orderedIndices = new int[items.Length];
            var write = 0;
            for (var i = resumeIndex; i < items.Length; i++) orderedIndices[write++] = i;
            for (var i = resumeIndex - 1; i >= 0; i--) orderedIndices[write++] = i;

            var cursor = -1;
            var workers = Enumerable.Range(0, workerCount).Select(async _ =>
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var slot = Interlocked.Increment(ref cursor);
                    if (slot >= orderedIndices.Length) return;
                    var item = items[orderedIndices[slot]];
                    await _libraryService.PopulateCoversAsync(item, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    Backdrop.Offer(item.Cover1, preferred: slot == 0);
                }
            });
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException) { }
    }

    private ScrollViewer GetActiveLibraryScrollViewer()
    {
        if (FolderLibraryList.Visibility == Visibility.Visible)
        {
            _activeLibraryScrollViewer ??= FindChildScrollViewer(FolderLibraryList);
            if (_activeLibraryScrollViewer is not null) return _activeLibraryScrollViewer;
        }

        return LibraryScrollViewer;
    }

    private static ScrollViewer? FindChildScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindChildScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }

        return null;
    }

    private async Task AddLibraryAsync(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        if (!_libraryRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
        {
            _libraryRoots.Add(fullPath);
            _libraryService.SaveRoots(_libraryRoots);
        }
        ShowToast($"已添加书库“{new DirectoryInfo(fullPath).Name}”", 1500);
        await ShowFolderAsync(fullPath);
    }

    private async Task ApplyLayoutAndRenderAsync(int? maximumRenderWidth, bool keepPageSize)
    {
        if (!_viewModel.HasDocument || _viewModel.VisiblePages.Count == 0 ||
            (_onlineSelection is not null && ReaderSurface.Visibility != Visibility.Visible))
        {
            return;
        }

        var settings = GetLayoutSettings();
        // A newly visible scrollbar can change the viewport. Comparing the two
        // images should leave both the displayed page and its scroll offset alone.
        var renderWidths = keepPageSize
            ? _viewModel.VisiblePages.ToDictionary(page => page, page => settings.GetPixelWidth(page.DisplayWidth))
            : ApplyPageGeometry(settings, maximumRenderWidth);

        try
        {
            // Show a plain preview while opening a book. Only the full pass should
            // initialize DirectML or queue enhanced neighboring pages.
            var passSettings = settings.UsesAi && maximumRenderWidth.HasValue ? null : settings;
            if (await _viewModel.RenderVisibleAsync(renderWidths, _viewModel.BeginRenderPass(), passSettings))
            {
                // Real dimensions may differ from the snapshot placeholder. Correct the
                // layout without inserting another resize debounce before the next pass.
                _layoutRequestVersion++;
                _immediateLayoutPending = true;
            }
            if (settings.UsesAi && ComicPageProcessor.Unavailable(settings.ComicHd) && !_aiWarningShown)
            {
                _aiWarningShown = true;
                ShowToast("显卡增强不可用，已改用轻量增强", 3000);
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

    private PageLayoutSettings GetLayoutSettings()
    {
        // A previously zoomed page may still have scrollbars during the first fit pass.
        var useFullArea = _isFullScreen && _viewModel.FitMode == FitMode.FitPage;
        var width = useFullArea ? ReaderScrollViewer.ActualWidth : ReaderScrollViewer.ViewportWidth;
        var height = useFullArea ? ReaderScrollViewer.ActualHeight : ReaderScrollViewer.ViewportHeight;
        var inset = _isFullScreen ? 2 * FullScreenInset : 56;
        return new PageLayoutSettings(Math.Max(320, width - inset), Math.Max(320, height - inset),
            _viewModel.FitMode, _viewModel.Zoom, VisualTreeHelper.GetDpi(this).DpiScaleX,
            IsFullScreen: _isFullScreen, EnhanceMonochrome: _viewModel.EnhanceMonochrome,
            AiDenoise: _viewModel.Enhancement == ImageEnhancement.AiDenoise,
            ComicHd: _viewModel.Enhancement == ImageEnhancement.ComicHd);
    }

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

    private async Task ProcessLayoutRequestsAsync(bool keepPageSize = false)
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
                var previewCap = isInitialPreview && ShouldUseInitialPreview() ? 768 : (int?)null;
                await ApplyLayoutAndRenderAsync(previewCap, keepPageSize && !isInitialPreview);
                keepPageSize = false;
                if (previewCap is null && passVersion == _layoutRequestVersion)
                {
                    StartOnlineChapterPrefetch();
                    return;
                }
                if (previewCap is not null)
                {
                    // Paint the preview frame immediately, then upgrade to full DPI without waiting 90ms.
                    await Dispatcher.Yield(DispatcherPriority.Render);
                    continue;
                }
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

    private bool ShouldUseInitialPreview()
    {
        if (!_viewModel.HasDocument || _viewModel.VisiblePages.Count == 0) return false;
        var settings = GetLayoutSettings();
        var sizes = _viewModel.VisiblePages.Select(page => page.PageSize).ToArray();
        var layout = settings.Calculate(sizes);
        return settings.UsesAi || layout.Any(size => size.PixelWidth > 896);
    }

    private async void Navigate(bool next)
    {
        if (!_viewModel.HasDocument || _isSwitchingBook ||
            ReaderSurface.Visibility != Visibility.Visible)
        {
            return;
        }

        FinishSlideAnimation();
        StopPanInertia();
        var previousPage = _viewModel.CurrentPage;
        var outgoingPages = _viewModel.VisiblePages.ToArray();

        _suppressCollectionLayout = true;
        try
        {
            if (next)
            {
                _viewModel.GoNext();
            }
            else
            {
                _viewModel.GoPrevious();
            }
        }
        finally
        {
            _suppressCollectionLayout = false;
        }

        if (_viewModel.CurrentPage == previousPage)
        {
            FinishSlideAnimation();
            if (!CanSwitchQueue(next ? 1 : -1))
            {
                if (IsLoaded)
                {
                    ShowToast(next ? "已到达最后一页" : "已经是第一页", 1200);
                }
                return;
            }
            await SwitchBookAsync(next ? 1 : -1);
            return;
        }

        SyncSlider();
        var settings = GetLayoutSettings();
        var renderWidths = ApplyPageGeometry(settings);
        ReaderScrollViewer.ScrollToVerticalOffset(0);
        if (ReaderScrollViewer.ScrollableWidth > 0)
        {
            ReaderScrollViewer.ScrollToHorizontalOffset(_viewModel.RightToLeft ? ReaderScrollViewer.ScrollableWidth : 0);
        }
        // Bind cached bitmaps synchronously before the slide animation starts (zero loading flash).
        var allCached = _viewModel.TryApplyCachedVisible(renderWidths, settings);
        StartSlideAnimation(next, outgoingPages);
        if (allCached)
        {
            _layoutDebounce.Stop();
            StartOnlineChapterPrefetch();
            return;
        }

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
            var bookName = Directory.Exists(nextPath)
                ? new DirectoryInfo(nextPath).Name
                : Path.GetFileNameWithoutExtension(nextPath);
            ShowToast($"已切换至{(offset > 0 ? "下一卷" : "上一卷")}：{bookName}（{nextIndex + 1}/{_playbackQueue.Length}）", 2000);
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
            if (e.PropertyName == nameof(ReaderViewModel.CurrentPage))
            {
                RecordLocalProgress();
            }
        }
        else if (e.PropertyName == nameof(ReaderViewModel.HasDocument))
        {
            UpdateNavigationChrome();
        }
        else if (e.PropertyName == nameof(ReaderViewModel.Enhancement) && IsLoaded && !_applyingPreferences)
        {
            FinishSlideAnimation();
            if (_layoutPassRunning || _layoutDebounce.IsEnabled)
            {
                ScheduleLayout();
            }
            else
            {
                _ = ProcessLayoutRequestsAsync(keepPageSize: true);
            }
            CaptureAndSchedulePreferencesSave();
            ShowToast(_viewModel.Enhancement switch
            {
                ImageEnhancement.ComicHd => "漫画高清 · 按 H 对比原图",
                ImageEnhancement.AiDenoise => "AI 降噪 2× · SPANV2",
                ImageEnhancement.Monochrome => "已开启黑白增强",
                _ => "已恢复原图"
            }, 1000);
            if (!IsAnyReaderOverlayOpen()) RestoreReaderFocus();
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
        if (sender is not Button { DataContext: LibraryItemViewModel item }) return;
        if (item.IsFolder)
        {
            await ShowFolderAsync(item.FullPath);
            return;
        }

        // Reuse the already-loaded folder items as the playback queue (zero UI-thread disk I/O).
        var source = _allFolderItems.Length > 0 ? _allFolderItems : _currentLibraryItems;
        IReadOnlyList<string>? queue = source.Length > 0
            ? source.Where(entry => entry.IsBook).Select(entry => entry.FullPath).ToArray()
            : null;

        await OpenFileAsync(item.FullPath, queue);
    }

    private async void LibraryBackButton_Click(object sender, RoutedEventArgs e) =>
        await NavigateLibraryBackAsync();

    private async Task NavigateLibraryBackAsync()
    {
        if (_currentLibraryPath is null)
        {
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
        await RemoveLibraryRootAsync(_currentLibraryPath);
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
        CaptureAndSchedulePreferencesSave();
        if (IsLoaded) ShowToast("单页阅读", 1100);
        RestoreReaderFocus();
    }

    private void DoublePageButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ReaderMode = ReaderMode.DoublePage;
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        if (IsLoaded) ShowToast("双页阅读", 1100);
        RestoreReaderFocus();
    }

    private void LayoutOption_Click(object sender, RoutedEventArgs e)
    {
        FinishSlideAnimation();
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        if (IsLoaded)
        {
            if (ReferenceEquals(sender, RightToLeftOption))
            {
                ShowToast(_viewModel.RightToLeft ? "日漫模式（从右到左）" : "普通模式（从左到右）", 1200);
            }
            else if (ReferenceEquals(sender, KeepCoverOption))
            {
                ShowToast(_viewModel.KeepCoverSingle ? "封面单独显示：开启" : "封面单独显示：关闭", 1200);
            }
        }
        RestoreReaderFocus();
    }

    private void FitModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _applyingPreferences)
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
        ResetReaderScrollForTurn();
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        RestoreReaderFocus();
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        ChangeZoom(1 / 1.15);
        RestoreReaderFocus();
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        ChangeZoom(1.15);
        RestoreReaderFocus();
    }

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

        CaptureAndSchedulePreferencesSave();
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

    private void FullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullScreen();
        RestoreReaderFocus();
    }

    private void ToggleFullScreen()
    {
        var entering = !_isFullScreen;
        WindowEdge.BorderThickness = new Thickness(entering ? 0 : 1);
        ReaderHost.Margin = new Thickness(entering ? FullScreenInset : 12);
        Resources["ReaderSpreadGap"] = new Thickness(entering ? PageLayoutSettings.FullScreenPageGap : 0, 0, 0, 0);
        Resources["ReaderPageMargin"] = new Thickness(entering ? 0 : 6);
        Resources["ReaderPageBorderThickness"] = new Thickness(entering ? 0 : 1);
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
            FullscreenLeftGroup.Visibility = Visibility.Visible;
            FullScreenButton.ToolTip = "退出全屏（F11 / Esc）";
            if (TryFindResource("IconExitFullscreen") is Geometry exitIcon) FullScreenButtonIcon.Data = exitIcon;
            WindowState = WindowState.Maximized;
            SetReaderChromeVisible(false, immediate: true);
            _cursorHideTimer.Start();
            if (IsLoaded)
            {
                ShowToast("已进入全屏 · 点击中央或移至边缘唤出工具栏 · Esc / F11 退出", 2200);
            }
            return;
        }

        _cursorHideTimer.Stop();
        ReaderSurface.Cursor = null;
        SliderHoverPreview.Visibility = Visibility.Collapsed;
        SetReaderChromeVisible(false, immediate: true);
        Grid.SetRowSpan(TopToolbar, 1);
        TopToolbar.Visibility = Visibility.Visible;
        TopToolbar.Opacity = 1;
        TopToolbar.IsHitTestVisible = true;
        TopToolbarTransform.Y = 0;
        TitleBar.Visibility = Visibility.Visible;
        TitleBarRow.Height = new GridLength(52);
        FullscreenLeftGroup.Visibility = Visibility.Collapsed;
        FullScreenButton.ToolTip = "进入全屏（F11）";
        if (TryFindResource("IconFullscreen") is Geometry enterIcon) FullScreenButtonIcon.Data = enterIcon;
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

    private void HandleReaderClick(double horizontalPosition)
    {
        if (_isFullScreen && _isReaderChromeVisible)
        {
            SetReaderChromeVisible(false);
        }
        else if (_isFullScreen && horizontalPosition >= 0.35 && horizontalPosition <= 0.65)
        {
            SetReaderChromeVisible(true);
        }
        else
        {
            NavigateSide(left: horizontalPosition < 0.5);
        }
    }

    private void NavigateSide(bool left) => Navigate(next: left == _viewModel.RightToLeft);

    private static bool IsReaderControl(DependencyObject? source)
    {
        for (var current = source; current is not null;
             current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or RangeBase or TextBoxBase or PasswordBox or ComboBox)
                return true;
        }
        return false;
    }

    private static bool IsTextInputControl(DependencyObject? source)
    {
        for (var current = source; current is not null;
             current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBoxBase or PasswordBox) return true;
            if (current is ComboBox { IsDropDownOpen: true }) return true;
        }
        return false;
    }

    private void SetReaderChromeVisible(bool visible, bool immediate = false)
    {
        // 浮条高度 58 + 底部边距 24，隐藏时整体沉到 84px 之下
        const double hiddenOffset = 84;
        _isReaderChromeVisible = visible;
        var version = ++_readerChromeAnimationVersion;

        if (visible)
        {
            _cursorHideTimer.Stop();
            ReaderSurface.Cursor = null;
            HideEdgeHoverCues();
        }
        else
        {
            SliderHoverPreview.Visibility = Visibility.Collapsed;
            if (_isFullScreen)
            {
                _cursorHideTimer.Stop();
                _cursorHideTimer.Start();
            }
        }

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
        ResetReaderScrollForTurn();
        ScheduleLayout();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        var inTextInput = IsTextInputControl(e.OriginalSource as DependencyObject);

        // 1. Overlays take top priority
        if (ReaderSettingsOverlay.Visibility == Visibility.Visible)
        {
            if (key == Key.Escape || (key == Key.Left && modifiers == ModifierKeys.Alt))
            {
                CloseReaderSettings();
                e.Handled = true;
                return;
            }
            if (key is Key.F1 or Key.OemQuestion or Key.F11 || (modifiers == ModifierKeys.Control && key == Key.O))
            {
                CloseReaderSettings();
            }
            else if (key is not (Key.R or Key.C or Key.T or Key.E or Key.I or Key.H))
            {
                return;
            }
        }

        if (ShortcutsOverlay.Visibility == Visibility.Visible)
        {
            if (key is Key.Escape or Key.F1 or Key.OemQuestion)
            {
                CloseShortcutsOverlay();
                e.Handled = true;
            }
            return;
        }

        if (JumpPageOverlay.Visibility == Visibility.Visible)
        {
            if (key == Key.Escape)
            {
                CloseJumpPageOverlay();
                e.Handled = true;
            }
            return;
        }

        if (ReaderDrawerOverlay.Visibility == Visibility.Visible)
        {
            if (key is Key.Escape or Key.B)
            {
                CloseReaderDrawer();
                e.Handled = true;
            }
            return;
        }

        // 2. Global Alt+Left back navigation & F1 / ? shortcut sheet
        if (modifiers == ModifierKeys.Alt && key == Key.Left)
        {
            NavigateBackGlobal();
            e.Handled = true;
            return;
        }

        if (!inTextInput && (key == Key.F1 || key == Key.OemQuestion))
        {
            ToggleShortcutsOverlay();
            e.Handled = true;
            return;
        }

        // 3. Global Ctrl+O open comic
        if (modifiers == ModifierKeys.Control && key == Key.O)
        {
            OpenButton_Click(sender, e);
            e.Handled = true;
            return;
        }

        // 4. Embedded online library routing
        if (OnlineSurface.Visibility == Visibility.Visible)
        {
            if (modifiers == ModifierKeys.Control && key == Key.F && OnlineSurface.Content is OnlineLibraryView searchBrowser)
            {
                searchBrowser.FocusSearchOrFilter();
                e.Handled = true;
                return;
            }
            if (key == Key.Escape && OnlineSurface.Content is OnlineLibraryView browser)
            {
                browser.GoBack();
                e.Handled = true;
            }
            return;
        }

        // 5. Local library routing
        if (LibrarySurface.Visibility == Visibility.Visible)
        {
            if (modifiers == ModifierKeys.Control && key == Key.F && LibraryToolsBar.Visibility == Visibility.Visible)
            {
                LibraryFilterBox.Focus();
                LibraryFilterBox.SelectAll();
                e.Handled = true;
                return;
            }
            if (!inTextInput && key is Key.Escape or Key.Back && _currentLibraryPath is not null)
            {
                _ = NavigateLibraryBackAsync();
                e.Handled = true;
            }
            return;
        }

        // 6. Reader surface routing
        if (key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (key == Key.Escape)
        {
            if (_isFullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }
            if (!inTextInput && _viewModel.HasDocument)
            {
                LibraryButton_Click(sender, e);
                e.Handled = true;
                return;
            }
        }

        // Only yield to text inputs or open dropdowns — toolbar buttons must NEVER break reading keys.
        if (inTextInput) return;

        switch (key)
        {
            case Key.F5 when _viewModel.HasDocument:
                ScheduleLayout();
                if (IsLoaded) ShowToast("正在刷新当前页…", 1000);
                e.Handled = true;
                break;
            case Key.Left:
            case Key.A when modifiers == ModifierKeys.None:
                NavigateSide(left: true);
                e.Handled = true;
                break;
            case Key.Right:
            case Key.D when modifiers == ModifierKeys.None:
                NavigateSide(left: false);
                e.Handled = true;
                break;
            case Key.Up:
            case Key.W when modifiers == ModifierKeys.None:
                if (ReaderScrollViewer.ScrollableHeight > 1 && ReaderScrollViewer.VerticalOffset > 2)
                {
                    ReaderScrollViewer.ScrollToVerticalOffset(Math.Max(0, ReaderScrollViewer.VerticalOffset - 160));
                }
                else
                {
                    Navigate(next: false);
                }
                e.Handled = true;
                break;
            case Key.Down:
            case Key.S when modifiers == ModifierKeys.None:
                if (ReaderScrollViewer.ScrollableHeight > 1 &&
                    ReaderScrollViewer.VerticalOffset < ReaderScrollViewer.ScrollableHeight - 2)
                {
                    ReaderScrollViewer.ScrollToVerticalOffset(
                        Math.Min(ReaderScrollViewer.ScrollableHeight, ReaderScrollViewer.VerticalOffset + 160));
                }
                else
                {
                    Navigate(next: true);
                }
                e.Handled = true;
                break;
            case Key.Space:
                Navigate(next: !modifiers.HasFlag(ModifierKeys.Shift));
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
            case Key.Home when _viewModel.HasDocument:
                JumpToZeroBasedPage(0);
                e.Handled = true;
                break;
            case Key.End when _viewModel.HasDocument && _viewModel.PageCount > 0:
                JumpToZeroBasedPage(_viewModel.PageCount - 1);
                e.Handled = true;
                break;
            case Key.G when _viewModel.HasDocument && (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Control):
                OpenJumpPageOverlay();
                e.Handled = true;
                break;
            case Key.B when _viewModel.HasDocument && modifiers == ModifierKeys.None:
                ToggleReaderDrawer();
                e.Handled = true;
                break;
            case Key.F when modifiers == ModifierKeys.None:
                CycleFitMode();
                e.Handled = true;
                break;
            case Key.M when modifiers == ModifierKeys.None:
                ToggleReaderModeWithFeedback();
                e.Handled = true;
                break;
            case Key.R when modifiers == ModifierKeys.None:
                ToggleRightToLeftWithFeedback();
                e.Handled = true;
                break;
            case Key.C when modifiers == ModifierKeys.None:
                ToggleKeepCoverWithFeedback();
                e.Handled = true;
                break;
            case Key.H when modifiers == ModifierKeys.None && _viewModel.HasDocument:
            case Key.I when modifiers == ModifierKeys.None && _viewModel.HasDocument:
                if (!e.IsRepeat)
                {
                    var mode = key == Key.H ? ImageEnhancement.ComicHd : ImageEnhancement.AiDenoise;
                    _viewModel.Enhancement = _viewModel.Enhancement == mode ? ImageEnhancement.Original : mode;
                }
                e.Handled = true;
                break;
            case Key.E when modifiers == ModifierKeys.None:
                if (!e.IsRepeat) _viewModel.EnhanceMonochrome = !_viewModel.EnhanceMonochrome;
                e.Handled = true;
                break;
            case Key.T when modifiers == ModifierKeys.None:
                CycleReaderTheme();
                e.Handled = true;
                break;
            case Key.OemOpenBrackets when _viewModel.HasDocument:
                PrevQueueButton_Click(sender, e);
                e.Handled = true;
                break;
            case Key.OemCloseBrackets when _viewModel.HasDocument:
                NextQueueButton_Click(sender, e);
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                if (modifiers is ModifierKeys.None or ModifierKeys.Control)
                {
                    ResetZoom();
                    e.Handled = true;
                }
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
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ||
            ReaderSurface.Visibility != Visibility.Visible)
        {
            return;
        }

        var anchor = e.GetPosition(ReaderScrollViewer);
        ChangeZoom(e.Delta > 0 ? 1.12 : 1 / 1.12, anchor);
        e.Handled = true;
    }

    private void ReaderScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewModel.HasDocument || ReaderSurface.Visibility != Visibility.Visible ||
            e.Delta == 0 || IsAnyReaderOverlayOpen() ||
            IsReaderControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        // Shift + wheel scrolls horizontally when zoomed in.
        if (Keyboard.Modifiers == ModifierKeys.Shift)
        {
            if (ReaderScrollViewer.ScrollableWidth > 1)
            {
                StopPanInertia();
                var target = Math.Clamp(ReaderScrollViewer.HorizontalOffset - e.Delta * 0.9,
                    0, ReaderScrollViewer.ScrollableWidth);
                ReaderScrollViewer.ScrollToHorizontalOffset(target);
                e.Handled = true;
            }
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None) return;

        // Consume the wheel even during the cooldown so it cannot also scroll unexpectedly.
        e.Handled = true;
        if (_isSwitchingBook) return;

        var direction = Math.Sign(e.Delta); // -1 = down/next, +1 = up/prev
        var now = Environment.TickCount64;

        // When zoomed or in FitWidth with vertical overflow, scroll smoothly within the page
        // first, then seamlessly turn pages when scrolling past the top/bottom edge.
        if (ReaderScrollViewer.ScrollableHeight > 1)
        {
            StopPanInertia();
            var atBottom = ReaderScrollViewer.VerticalOffset >= ReaderScrollViewer.ScrollableHeight - 2;
            var atTop = ReaderScrollViewer.VerticalOffset <= 2;

            if (direction < 0 && !atBottom)
            {
                _wheelEdgeDirection = 0;
                ReaderScrollViewer.ScrollToVerticalOffset(
                    Math.Min(ReaderScrollViewer.ScrollableHeight, ReaderScrollViewer.VerticalOffset - e.Delta * 0.95));
                return;
            }

            if (direction > 0 && !atTop)
            {
                _wheelEdgeDirection = 0;
                ReaderScrollViewer.ScrollToVerticalOffset(
                    Math.Max(0, ReaderScrollViewer.VerticalOffset - e.Delta * 0.95));
                return;
            }

            // Brief edge resistance prevents momentum scrolling from accidentally skipping a page.
            if (_wheelEdgeDirection != direction)
            {
                _wheelEdgeDirection = direction;
                _wheelEdgeHitAt = now;
                return;
            }

            if (now - _wheelEdgeHitAt < 220)
            {
                return;
            }

            _wheelEdgeDirection = 0;
            _lastWheelPageTurnAt = now;
            _lastWheelPageTurnDirection = direction;
            Navigate(next: direction < 0);
            return;
        }

        if (direction == _lastWheelPageTurnDirection && now - _lastWheelPageTurnAt < 190)
            return;

        _lastWheelPageTurnAt = now;
        _lastWheelPageTurnDirection = direction;
        Navigate(next: e.Delta < 0);
    }

    private void LibraryScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scroller = GetActiveLibraryScrollViewer();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ||
            scroller.ScrollableHeight <= 0)
        {
            return;
        }

        const double speedMultiplier = 1.8;
        var current = scroller.VerticalOffset;
        var baseTarget = _isLibraryScrollAnimating ? _libraryScrollTarget : current;
        var target = Math.Clamp(
            baseTarget - e.Delta * speedMultiplier,
            0,
            scroller.ScrollableHeight);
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
        GetActiveLibraryScrollViewer().ScrollToVerticalOffset(offset);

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
        _libraryScrollTarget = GetActiveLibraryScrollViewer().VerticalOffset;
    }

    private void ReaderViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isFullScreen) ReaderHost.Margin = new Thickness(FullScreenInset);
        ScheduleLayout();
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            if (Directory.Exists(files[0]) &&
                !ImageComicDocument.DirectoryContainsImages(files[0])) _ = AddLibraryAsync(files[0]);
            else _ = OpenFileAsync(files[0]);
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        Backdrop.Clear();
        ++_shelfDisplayVersion;
        _gamepadCancellation.Cancel();
        SaveLocalHistory();
        SavePreferencesSync();
        _onlineBrowser?.Suspend();
        _onlineDetailBrowser?.Suspend();
        _onlineCancellation.Cancel();
        CancelOnlineChapterPrefetch();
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
        _toastTimer.Stop();
        _cursorHideTimer.Stop();
        StopPanInertia();
        StopLibraryScrollAnimation();
        FinishSlideAnimation();
        _libraryLoadCancellation.Cancel();
        _libraryLoadCancellation.Dispose();
        _viewModel.Dispose();
        _onlineCache?.Dispose();
        _sourceCatalog?.Dispose();
    }
}
