using System.Windows;
using System.Windows.Threading;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Zaimanhua;

namespace PAPERLEAP;

public partial class MainWindow
{
    private static readonly string OnlineDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP");
    private readonly CancellationTokenSource _onlineCancellation = new();
    private OnlineImageCache? _onlineCache;
    private SourceCatalog? _sourceCatalog;
    private OnlineSelection? _onlineSelection;
    private static string PluginDirectory => Path.Combine(OnlineDataDirectory, "plugins");

    private void EnsureOnlineServices()
    {
        if (_sourceCatalog is null)
        {
            _sourceCatalog = new SourceCatalog([new KomiicChinaSource(), new KomiicSource(), new CopyMangaSource(), new ZaimanhuaSource()], PluginDirectory);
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
    }

    private async void OnlineButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSwitchingBook || _shelfNavigationBusy) return;
        try
        {
            await FlushOnlineProgressAsync();
            EnsureOnlineServices();
            var browser = new OnlineLibraryWindow(_sourceCatalog!, _onlineCache!, PluginDirectory, _onlineSelection, Shelf) { Owner = this };
            if (browser.ShowDialog() == true && browser.Selection is { } selection)
            {
                _isSwitchingBook = true;
                try { await OpenOnlineSelectionAsync(selection, selection.InitialPage); }
                finally { _isSwitchingBook = false; }
            }
            else if (LibrarySurface.Visibility == Visibility.Visible) await RefreshShelfAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { MessageBox.Show(this, exception.Message, "无法打开在线漫画", MessageBoxButton.OK, MessageBoxImage.Information); }
    }

    private async Task OpenOnlineSelectionAsync(OnlineSelection selection, int initialPage = 0)
    {
        _onlineCancellation.Token.ThrowIfCancellationRequested();
        await FlushOnlineProgressAsync();
        var chapter = selection.Chapters[selection.ChapterIndex];
        SaveLocalHistory();
        _localBookPath = null;
        _suppressProgress = true;
        try
        {
            await _viewModel.OpenAsync(() => new OnlineComicDocument(selection.Source.Id, selection.Comic.Id,
                chapter.Id, selection.Pages, _onlineCache!), $"{selection.Comic.Title} · {chapter.Title}");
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
        await FlushOnlineProgressAsync();
        ShowReader();
        EmptyState.Visibility = Visibility.Collapsed;
        SyncSlider();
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
        try
        {
            var chapter = current.Chapters[index];
            var token = _onlineCancellation.Token;
            var pages = await current.Source.GetPagesAsync(current.Comic.Id, chapter.Id, token);
            // Keep the current chapter intact when the new chapter is unavailable.
            using var preview = new OnlineComicDocument(current.Source.Id, current.Comic.Id, chapter.Id, pages, _onlineCache!);
            await preview.RenderAsync(RenderRequest.FullPage(0, 256), token);
            await OpenOnlineSelectionAsync(current with { ChapterIndex = index, Pages = pages }, offset < 0 ? int.MaxValue : 0);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _viewModel.ReportStatus("切换章节失败，再次翻页可重试。");
            MessageBox.Show(this, OnlineImageCache.DescribeError(exception), "无法切换章节", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { _isSwitchingBook = false; }
    }
}
