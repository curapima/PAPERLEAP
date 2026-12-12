using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PAPERLEAP.Online;
using PAPERLEAP.Library;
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

    private async Task RefreshShelfAsync(bool enteringLibrary = false)
    {
        if (_currentLibraryPath is not null || LibrarySurface.Visibility != Visibility.Visible) return;
        var version = ++_shelfDisplayVersion;
        if (!enteringLibrary) Backdrop.BeginView();
        OnlineShelfSection.Visibility = LocalLibraryHeading.Visibility = Visibility.Visible;
        RecentReadingSection.Visibility = Visibility.Collapsed;
        await FlushOnlineProgressAsync();
        if (version != _shelfDisplayVersion || _currentLibraryPath is not null) return;
        var items = Shelf.Books.Select(entry => new OnlineShelfItem(entry)).ToArray();
        var recent = Shelf.RecentBooks.Select(entry => new RecentReadingItem { OnlineEntry = entry })
            .Concat(_readingHistory.RecentBooks.Where(entry => File.Exists(entry.Path) || Directory.Exists(entry.Path))
                .Select(entry => new RecentReadingItem { LocalProgress = entry }))
            .OrderByDescending(item => item.ReadAt).Take(12).ToArray();
        RecentReadingItems.ItemsSource = recent;
        RecentReadingSection.Visibility = recent.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineShelfItems.ItemsSource = items;
        OnlineShelfEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineShelfCount.Text = $"{items.Length} 本";
        if (Shelf.LoadWarning is { } warning) ShelfMessage.Text = warning;
        UpdateShelfMessageBanner();
        var covers = items.Select(async item =>
        {
            var cover = await OnlineShelfItem.LoadCoverAsync(Shelf.CoverPath(item.Entry.SourceId, item.Entry.Comic.Id));
            if (version == _shelfDisplayVersion) item.Cover = cover;
        });
        var recentCovers = recent.Select(async item =>
        {
            if (item.OnlineEntry is { } entry)
            {
                var cover = await OnlineShelfItem.LoadCoverAsync(Shelf.CoverPath(entry.SourceId, entry.Comic.Id));
                if (version == _shelfDisplayVersion) item.Cover = cover;
            }
            else if (item.LocalProgress is { } local)
            {
                var book = new LibraryItemViewModel { Name = item.Title, FullPath = local.Path, IsFolder = false };
                try
                {
                    await _libraryService.PopulateCoversAsync(book, _onlineCancellation.Token);
                    if (version == _shelfDisplayVersion) item.Cover = book.Cover1;
                }
                catch (OperationCanceledException) { }
                catch (Exception) { /* A recent book stays usable when its cover cannot be rendered. */ }
            }
        });
        await Task.WhenAll(covers.Concat(recentCovers));
        if (version != _shelfDisplayVersion) return;
        var cover = recent.Select(item => item.Cover).FirstOrDefault(image => image is not null)
            ?? items.Select(item => item.Cover).FirstOrDefault(image => image is not null);
        Backdrop.Offer(cover, preferred: true);
        if (cover is null && !enteringLibrary)
            Backdrop.Offer(_currentLibraryItems.FirstOrDefault(item => item.Cover1 is not null)?.Cover1);
    }

    private async void RecentRead_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RecentReadingItem item } || _shelfNavigationBusy || _isSwitchingBook) return;
        if (item.OnlineEntry is { } entry) await ReadShelfItemAsync(new OnlineShelfItem(entry));
        else if (item.LocalProgress is { } local) await OpenFileAsync(local.Path, initialPage: local.PageIndex);
    }

    private async void ShelfRead_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineShelfItem item }) await ReadShelfItemAsync(item);
    }

    private async Task ReadShelfItemAsync(OnlineShelfItem item)
    {
        if (_shelfNavigationBusy || _isSwitchingBook) return;
        _shelfNavigationBusy = true;
        _shelfOpenCancellation?.Dispose();
        _shelfOpenCancellation = CancellationTokenSource.CreateLinkedTokenSource(_onlineCancellation.Token);
        var token = _shelfOpenCancellation.Token;
        OnlineShelfItems.IsEnabled = RecentReadingItems.IsEnabled = false;
        ShelfMessage.Text = $"正在打开《{item.Title}》…";
        UpdateShelfMessageBanner();
        try
        {
            EnsureOnlineServices();
            var source = _sourceCatalog!.Sources.FirstOrDefault(s => s.Id == item.Entry.SourceId);
            if (source is null) throw new InvalidOperationException($"漫画源“{item.SourceName}”当前不可用，请恢复相应插件后重试。书架和进度已保留。");
            var entry = Shelf.Find(item.Entry.SourceId, item.Entry.Comic.Id) ?? item.Entry;
            var chapters = await _onlineContent!.GetChaptersAsync(source, entry.Comic.Id, token);
            var resume = ShelfResume.Resolve(chapters, entry.Progress);
            var chapter = resume.Chapters[resume.Index];
            var pages = await _onlineContent.GetPagesAsync(source, entry.Comic.Id, chapter.Id, token);
            var page = Math.Clamp(resume.PageIndex, 0, Math.Max(0, pages.Count - 1));
            // Verify the resumed page before replacing an already open document.
            using var preview = new Rendering.Images.OnlineComicDocument(source.Id, entry.Comic.Id, chapter.Id, pages, _onlineCache!);
            await preview.RenderAsync(Rendering.RenderRequest.FullPage(page, 256), token);
            token.ThrowIfCancellationRequested();
            _isSwitchingBook = true;
            _returnToOnlineBrowser = false;
            try { await OpenOnlineSelectionAsync(new(source, entry.Comic, resume.Chapters, resume.Index, pages, page), page); }
            finally { _isSwitchingBook = false; }
            _returnToOnlineBrowser = false;
            ShelfMessage.Text = "";
            UpdateShelfMessageBanner();
        }
        catch (OperationCanceledException) { ShelfMessage.Text = "已取消打开。"; UpdateShelfMessageBanner(); }
        catch (Exception exception) { ShelfMessage.Text = OnlineImageCache.DescribeError(exception); UpdateShelfMessageBanner(); }
        finally { _shelfNavigationBusy = false; OnlineShelfItems.IsEnabled = RecentReadingItems.IsEnabled = true; }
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
            _onlineDetailBrowser?.Suspend();
            _onlineDetailBrowser = CreateOnlineBrowser(Shelf.Find(item.Entry.SourceId, item.Entry.Comic.Id) ?? item.Entry);
            ShowOnlineBrowser(_onlineDetailBrowser);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShelfMessage.Text = OnlineImageCache.DescribeError(exception); UpdateShelfMessageBanner(); }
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
            UpdateShelfMessageBanner();
            await RefreshShelfAsync();
        }
        catch (Exception exception) { ShelfMessage.Text = exception.Message; UpdateShelfMessageBanner(); }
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
            UpdateShelfMessageBanner();
            await RefreshShelfAsync();
        }
        catch (Exception exception) { ShelfMessage.Text = exception.Message; UpdateShelfMessageBanner(); }
    }
}
