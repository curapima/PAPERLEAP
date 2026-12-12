using System.Windows;
using System.Windows.Threading;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Zaimanhua;
using PAPERLEAP.Sources.Web;

namespace PAPERLEAP;

public partial class MainWindow
{
    private static readonly string OnlineDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP");
    private readonly CancellationTokenSource _onlineCancellation = new();
    private OnlineImageCache? _onlineCache;
    private OnlineContentStore? _onlineContent;
    private SourceCatalog? _sourceCatalog;
    private OnlineSelection? _onlineSelection;
    private static string PluginDirectory => Path.Combine(OnlineDataDirectory, "plugins");

    private void EnsureOnlineServices()
    {
        if (_sourceCatalog is null)
        {
            _sourceCatalog = new SourceCatalog([new KomiicChinaSource(), new KomiicSource(), new CopyMangaSource(), new ZaimanhuaSource(), .. WebSources.Create()], PluginDirectory);
            var settingsStore = new SourceSettingsStore(Path.Combine(OnlineDataDirectory, "source-settings"));
            foreach (var source in _sourceCatalog.Sources.OfType<IConfigurableComicSource>())
            {
                try
                {
                    if (settingsStore.Load(source.Id) is { } settings) source.Configure(settings);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    MessageBox.Show(this, $"{source.Name}的设置无法读取，已使用默认线路。请在“源设置”重新填写。",
                        "漫画源设置", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }
        _onlineCache ??= new OnlineImageCache(Path.Combine(OnlineDataDirectory, "online-cache"));
        _onlineContent ??= new OnlineContentStore(_onlineCache);
    }

    private OnlineLibraryView? _onlineBrowser;
    private OnlineLibraryView? _onlineDetailBrowser;
    private bool _returnToOnlineBrowser;
    private sealed record ChapterPrefetch(int Index, CancellationTokenSource Cancellation,
        Task<IReadOnlyList<OnlinePage>> Pages);
    private ChapterPrefetch? _chapterPrefetch;

    private async void OnlineButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSwitchingBook || _shelfNavigationBusy) return;
        try
        {
            await FlushOnlineProgressAsync();
            EnsureOnlineServices();
            _onlineBrowser ??= CreateOnlineBrowser();
            ShowOnlineBrowser(_onlineBrowser);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { ShowToast($"无法打开在线书库：{exception.Message}", 3200); }
    }

    private async void OnlineChapters_Click(object sender, RoutedEventArgs e)
    {
        if (_isSwitchingBook || _shelfNavigationBusy || _onlineSelection is not { } current) return;
        await FlushOnlineProgressAsync();
        _onlineDetailBrowser?.Suspend();
        _onlineDetailBrowser = CreateOnlineBrowser(Shelf.Find(current.Source.Id, current.Comic.Id)
            ?? new(current.Source.Id, current.Source.Name, current.Source.Website.ToString(), current.Comic, DateTimeOffset.UtcNow, false));
        ShowOnlineBrowser(_onlineDetailBrowser);
    }

    private OnlineLibraryView CreateOnlineBrowser(OnlineShelfEntry? entry = null)
    {
        var browser = new OnlineLibraryView(_sourceCatalog!, _onlineCache!, PluginDirectory,
            shelf: Shelf, shelfEntry: entry, preferences: _preferencesStore);
        browser.HomeRequested += async (_, _) => await ShowLibraryRootAsync();
        browser.OpenSelectionAsync = async selection =>
        {
            if (_isSwitchingBook || _shelfNavigationBusy) return;
            _isSwitchingBook = true;
            var previousReturn = _returnToOnlineBrowser;
            _returnToOnlineBrowser = true;
            try
            {
                await OpenOnlineSelectionAsync(selection, selection.InitialPage);
            }
            catch { _returnToOnlineBrowser = previousReturn; throw; }
            finally { _isSwitchingBook = false; }
        };
        return browser;
    }

    private void ShowOnlineBrowser(OnlineLibraryView browser)
    {
        ShowLibraryChrome();
        _libraryLoadCancellation.Cancel();
        LibrarySurface.Visibility = Visibility.Collapsed;
        browser.Backdrop = Backdrop;
        OnlineSurface.Content = browser;
        OnlineSurface.Visibility = Visibility.Visible;
        UpdateNavigationChrome();
        browser.Resume();
    }

    private void HideOnlineBrowser()
    {
        if (OnlineSurface.Visibility == Visibility.Visible && OnlineSurface.Content is OnlineLibraryView browser)
        {
            browser.Backdrop = null;
            browser.Suspend();
        }
        OnlineSurface.Visibility = Visibility.Collapsed;
        UpdateNavigationChrome();
    }

    private async Task OpenOnlineSelectionAsync(OnlineSelection selection, int initialPage = 0)
    {
        _onlineCancellation.Token.ThrowIfCancellationRequested();
        // The edge may still be downloading the second page when the first is ready.
        // Retain those transfers only when entering that exact chapter and page list.
        if (_chapterPrefetch is not { Pages.IsCompletedSuccessfully: true } entering ||
            entering.Index != selection.ChapterIndex || !ReferenceEquals(entering.Pages.Result, selection.Pages))
        {
            CancelOnlineChapterPrefetch();
        }
        await FlushOnlineProgressAsync();
        var chapter = selection.Chapters[selection.ChapterIndex];
        SaveLocalHistory();
        _localBookPath = null;
        _suppressProgress = true;
        try
        {
            await _viewModel.OpenAsync(() => new OnlineComicDocument(selection.Source.Id, selection.Comic.Id,
                chapter.Id, selection.Pages, _onlineCache!, selection.Source is IAccountComicSource),
                $"{selection.Comic.Title} · {chapter.Title}");
            _localBookPath = null;
            _onlineSelection = selection;
            _viewModel.GoToPage(initialPage);
            _onlineSelection = selection with { InitialPage = _viewModel.CurrentPage };
        }
        finally { _suppressProgress = false; }
        if (_onlineCancellation.IsCancellationRequested) return;
        _currentLibraryPath = null;
        _playbackQueue = [];
        _playbackIndex = -1;
        try
        {
            await Shelf.RecordReadingAsync(selection.Source.Id, selection.Source.Name, selection.Source.Website.ToString(),
                selection.Comic, new(chapter.Id, chapter.Title, chapter.Group, _viewModel.CurrentPage,
                    _viewModel.PageCount, DateTimeOffset.UtcNow));
        }
        catch (Exception exception) { _viewModel.ReportStatus("阅读记录保存失败：" + exception.Message); }
        await FlushOnlineProgressAsync();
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

    private async Task SwitchOnlineChapterAsync(int offset)
    {
        if (_onlineSelection is not { } current) return;
        var index = current.ChapterIndex + offset;
        if ((uint)index >= (uint)current.Chapters.Count) return;
        _isSwitchingBook = true;
        _viewModel.ReportStatus("正在打开" + (offset > 0 ? "下一章…" : "上一章…"));
        if (_chapterPrefetch?.Index != index)
            ShowToast(offset > 0 ? "正在加载下一章…" : "正在加载上一章…", 2000);
        try
        {
            var chapter = current.Chapters[index];
            var token = _onlineCancellation.Token;
            var pages = _chapterPrefetch is { } pending && pending.Index == index &&
                !pending.Pages.IsFaulted && !pending.Pages.IsCanceled
                ? await pending.Pages
                : await _onlineContent!.GetPagesAsync(current.Source, current.Comic.Id, chapter.Id, token);
            // Keep the current chapter intact when the new chapter is unavailable.
            using var preview = new OnlineComicDocument(current.Source.Id, current.Comic.Id, chapter.Id, pages, _onlineCache!);
            await preview.RenderAsync(RenderRequest.FullPage(offset < 0 ? pages.Count - 1 : 0, 256), token);
            await OpenOnlineSelectionAsync(current with { ChapterIndex = index, Pages = pages }, offset < 0 ? int.MaxValue : 0);
            ShowToast($"已切换至{(offset > 0 ? "下一章" : "上一章")}：{chapter.Title}", 2000);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _viewModel.ReportStatus("切换章节失败，再次翻页可重试。");
            ShowToast($"切换章节失败：{OnlineImageCache.DescribeError(exception)}", 3400);
        }
        finally { _isSwitchingBook = false; }
    }

    private void StartOnlineChapterPrefetch()
    {
        if (_onlineSelection is not { } selection || _onlineContent is null ||
            ReaderSurface.Visibility != Visibility.Visible || _onlineCancellation.IsCancellationRequested) return;

        var backward = _viewModel.ReadingBackward;
        var index = selection.ChapterIndex + (backward ? -1 : 1);
        var remaining = backward ? _viewModel.CurrentPage
            : selection.Pages.Count - _viewModel.CurrentPage - _viewModel.VisiblePages.Count;
        var metered = selection.Source is IAccountComicSource;
        if ((uint)index >= (uint)selection.Chapters.Count || remaining > (metered ? 1 : 4))
        {
            if (_chapterPrefetch?.Index != selection.ChapterIndex) CancelOnlineChapterPrefetch();
            return;
        }
        if (_chapterPrefetch?.Index == index) return;

        CancelOnlineChapterPrefetch();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var pages = Task.Run(() => _onlineContent.GetPagesAsync(selection.Source, selection.Comic.Id,
            selection.Chapters[index].Id, token), token);
        _chapterPrefetch = new ChapterPrefetch(index, cancellation, pages);
        _ = PrefetchChapterEdgeAsync(selection.Source.Id, pages, backward, metered ? 1 : 3, token);
    }

    private void CancelOnlineChapterPrefetch()
    {
        if (_chapterPrefetch is not { } pending) return;
        _chapterPrefetch = null;
        pending.Cancellation.Cancel();
        pending.Cancellation.Dispose();
    }

    private async Task PrefetchChapterEdgeAsync(string sourceId, Task<IReadOnlyList<OnlinePage>> pagesTask,
        bool backward, int limit, CancellationToken token)
    {
        try
        {
            var pages = await pagesTask.ConfigureAwait(false);
            var edge = backward ? pages.TakeLast(limit).Reverse() : pages.Take(limit);
            await _onlineContent!.PrefetchPagesAsync(sourceId, edge.ToArray(), token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A missing, locked or cancelled adjacent chapter must not interrupt reading.
        }
    }
}
