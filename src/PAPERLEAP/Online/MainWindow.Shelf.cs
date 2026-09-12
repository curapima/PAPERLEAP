using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PAPERLEAP.Online;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP;

public partial class MainWindow
{
    private OnlineShelfStore? _onlineShelf;
    private OnlineShelfStore Shelf => _onlineShelf ??= new OnlineShelfStore(Path.Combine(OnlineDataDirectory, "online-shelf.json"));
    private readonly DispatcherTimer _shelfSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private bool _suppressProgress;
    private bool _shelfNavigationBusy;
    private bool _closeAfterShelfSave;
    private bool _shelfClosePending;
    private CancellationTokenSource? _shelfOpenCancellation;
    private OnlineShelfEntry? _lastRemovedShelfBook;
    private int _shelfDisplayVersion;

    private void InitializeShelf()
    {
        _shelfSaveTimer.Tick += async (_, _) => await FlushOnlineProgressAsync();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ReaderViewModel.CurrentPage) || _suppressProgress || _onlineSelection is null) return;
            _onlineSelection = _onlineSelection with { InitialPage = _viewModel.CurrentPage };
            _shelfSaveTimer.Stop();
            _shelfSaveTimer.Start();
        };
    }

    private async Task FlushOnlineProgressAsync()
    {
        _shelfSaveTimer.Stop();
        if (_onlineSelection is not { } selection || _suppressProgress) return;
        var chapter = selection.Chapters[selection.ChapterIndex];
        var progress = new OnlineReadingProgress(chapter.Id, chapter.Title, chapter.Group,
            _viewModel.CurrentPage, _viewModel.PageCount, DateTimeOffset.UtcNow);
        try { await Shelf.SaveProgressAsync(selection.Source.Id, selection.Comic.Id, progress); }
        catch (Exception exception) { _viewModel.ReportStatus("阅读进度保存失败：" + exception.Message); }
    }

    private async Task RefreshShelfAsync()
    {
        var version = ++_shelfDisplayVersion;
        OnlineShelfSection.Visibility = _currentLibraryPath is null ? Visibility.Visible : Visibility.Collapsed;
        LocalLibraryHeading.Visibility = _currentLibraryPath is null ? Visibility.Visible : Visibility.Collapsed;
        if (_currentLibraryPath is not null) return;
        await FlushOnlineProgressAsync();
        if (version != _shelfDisplayVersion || _currentLibraryPath is not null) return;
        var items = Shelf.Books.Select(entry => new OnlineShelfItem(entry)).ToArray();
        OnlineShelfItems.ItemsSource = items;
        OnlineShelfEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineShelfCount.Text = $"{items.Length} 本";
        if (Shelf.LoadWarning is { } warning) ShelfMessage.Text = warning;
        var covers = items.Select(async item =>
        {
            var cover = await OnlineShelfItem.LoadCoverAsync(Shelf.CoverPath(item.Entry.SourceId, item.Entry.Comic.Id));
            if (version == _shelfDisplayVersion) item.Cover = cover;
        });
        await Task.WhenAll(covers);
    }

    private async void ShelfRead_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OnlineShelfItem item } || _shelfNavigationBusy || _isSwitchingBook) return;
        _shelfNavigationBusy = true;
        _shelfOpenCancellation?.Dispose();
        _shelfOpenCancellation = CancellationTokenSource.CreateLinkedTokenSource(_onlineCancellation.Token);
        var token = _shelfOpenCancellation.Token;
        OnlineShelfItems.IsEnabled = false;
        ShelfMessage.Text = $"正在打开《{item.Title}》…";
        try
        {
            EnsureOnlineServices();
            var source = _sourceCatalog!.Sources.FirstOrDefault(s => s.Id == item.Entry.SourceId);
            if (source is null) throw new InvalidOperationException($"漫画源“{item.SourceName}”当前不可用，请恢复相应插件后重试。书架和进度已保留。");
            var entry = Shelf.Find(item.Entry.SourceId, item.Entry.Comic.Id) ?? item.Entry;
            var chapters = await source.GetChaptersAsync(entry.Comic.Id, token);
            var resume = ShelfResume.Resolve(chapters, entry.Progress);
            var chapter = resume.Chapters[resume.Index];
            var pages = await source.GetPagesAsync(entry.Comic.Id, chapter.Id, token);
            var page = Math.Clamp(resume.PageIndex, 0, Math.Max(0, pages.Count - 1));
            // Verify the resumed page before replacing an already open document.
            using var preview = new Rendering.Images.OnlineComicDocument(source.Id, entry.Comic.Id, chapter.Id, pages, _onlineCache!);
            await preview.RenderAsync(Rendering.RenderRequest.FullPage(page, 256), token);
            token.ThrowIfCancellationRequested();
            _isSwitchingBook = true;
            try { await OpenOnlineSelectionAsync(new(source, entry.Comic, resume.Chapters, resume.Index, pages, page), page); }
            finally { _isSwitchingBook = false; }
            ShelfMessage.Text = "";
        }
        catch (OperationCanceledException) { ShelfMessage.Text = "已取消打开。"; }
        catch (Exception exception) { ShelfMessage.Text = OnlineImageCache.DescribeError(exception); }
        finally { _shelfNavigationBusy = false; OnlineShelfItems.IsEnabled = true; }
    }

    private async void ShelfChapters_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OnlineShelfItem item } || _shelfNavigationBusy || _isSwitchingBook) return;
        try
        {
            await FlushOnlineProgressAsync();
            EnsureOnlineServices();
            if (!_sourceCatalog!.Sources.Any(s => s.Id == item.Entry.SourceId))
                throw new InvalidOperationException($"漫画源“{item.SourceName}”当前不可用，请恢复相应插件后重试。");
            var browser = new OnlineLibraryWindow(_sourceCatalog, _onlineCache!, PluginDirectory, null, Shelf,
                Shelf.Find(item.Entry.SourceId, item.Entry.Comic.Id) ?? item.Entry) { Owner = this };
            if (browser.ShowDialog() == true && browser.Selection is { } selection)
                await OpenOnlineSelectionAsync(selection, selection.InitialPage);
            else await RefreshShelfAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShelfMessage.Text = OnlineImageCache.DescribeError(exception); }
    }

    private async void ShelfRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OnlineShelfItem item }) return;
        try
        {
            await FlushOnlineProgressAsync();
            await Shelf.SetOnShelfAsync(item.Entry.SourceId, item.Entry.Comic.Id, false);
            _lastRemovedShelfBook = item.Entry;
            ShelfMessage.Text = $"已移出《{item.Title}》，阅读进度仍保留。";
            ShelfUndoButton.Visibility = Visibility.Visible;
            await RefreshShelfAsync();
        }
        catch (Exception exception) { ShelfMessage.Text = exception.Message; }
    }

    private async void ShelfUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRemovedShelfBook is not { } entry) return;
        try
        {
            await Shelf.SetOnShelfAsync(entry.SourceId, entry.Comic.Id, true);
            _lastRemovedShelfBook = null;
            ShelfUndoButton.Visibility = Visibility.Collapsed;
            ShelfMessage.Text = "已恢复到书架。";
            await RefreshShelfAsync();
        }
        catch (Exception exception) { ShelfMessage.Text = exception.Message; }
    }
}
