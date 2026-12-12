using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PAPERLEAP.Controls;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Online;

public sealed record OnlineSelection(IComicSource Source, OnlineComic Comic,
    IReadOnlyList<OnlineChapter> Chapters, int ChapterIndex, IReadOnlyList<OnlinePage> Pages, int InitialPage = 0);

public partial class OnlineLibraryView : UserControl
{
    internal ScrollViewer? GamepadScrollViewer => FindGamepadScrollViewer(
        DetailSurface.Visibility == Visibility.Visible ? ChapterList : ComicList);

    internal bool ConfirmGamepadSelection(UIElement focused)
    {
        if (DetailSurface.Visibility != Visibility.Visible ||
            (focused != ChapterList && !ChapterList.IsAncestorOf(focused))) return false;
        _ = ReadAsync();
        return true;
    }

    private static ScrollViewer? FindGamepadScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer scroll) return scroll;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var result = FindGamepadScrollViewer(VisualTreeHelper.GetChild(element, index));
            if (result is not null) return result;
        }
        return null;
    }

    private readonly OnlineImageCache _cache;
    private readonly OnlineContentStore _content;
    private readonly UserPreferencesStore? _preferences;
    private CancellationTokenSource? _downloadCancellation;
    private bool _downloading;
    private readonly string _pluginDirectory;
    private readonly OnlineSelection? _previous;
    private readonly OnlineShelfStore? _shelf;
    private readonly OnlineShelfEntry? _initialShelfEntry;
    private bool _addingToShelf;
    private readonly ObservableCollection<OnlineComicItem> _comics = [];
    private readonly HashSet<string> _comicIds = new(StringComparer.Ordinal);
    private IReadOnlyList<OnlineChapter> _chapters = [];
    private CancellationTokenSource? _queryCancellation;
    private CancellationTokenSource? _chapterCancellation;
    private CancellationTokenSource? _pageCancellation;
    private CancellationTokenSource? _coverCancellation;
    private string _keyword = "";
    private bool _queryBusy;
    private bool _chapterBusy;
    private bool _reading;
    public OnlineSelection? Selection { get; private set; }
    public Func<OnlineSelection, Task>? OpenSelectionAsync { get; set; }
    public event EventHandler? HomeRequested;
    private bool _initialized;
    private bool _forceChapters;
    private bool _hasMore;
    private bool _canLoadMore;
    private int _nextOffset;
    private bool _suspended;
    private bool _chapterDescending;
    private bool _suppressChapterFilter;

    // Smooth wheel scrolling for browse cover grid
    private double _browseScrollStart;
    private double _browseScrollTarget;
    private DateTime _browseScrollStartedAt;
    private TimeSpan _browseScrollDuration;
    private bool _isBrowseScrollAnimating;

    public bool IsDetailVisible => DetailSurface.Visibility == Visibility.Visible;
    internal LibraryBackdrop? Backdrop { get; set; }

    private void ComicCard_Preview(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OnlineComicItem item } card)
            _ = Backdrop?.PreviewAsync(card, item.Cover);
    }

    private void SetCover(OnlineComicItem item, BitmapSource image, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        item.Cover = image;
        if (IsDetailVisible)
        {
            if (item == ComicList.SelectedItem) Backdrop?.Offer(image, preferred: true);
        }
        else
        {
            Backdrop?.Offer(image, preferred: item == _comics.FirstOrDefault());
        }
    }
    internal bool IsChapterDescending => _chapterDescending;

    public OnlineLibraryView(SourceCatalog catalog, OnlineImageCache cache, string pluginDirectory,
        OnlineSelection? previous = null, OnlineShelfStore? shelf = null, OnlineShelfEntry? shelfEntry = null,
        UserPreferencesStore? preferences = null)
    {
        InitializeComponent();
        _cache = cache;
        _content = new OnlineContentStore(cache);
        _preferences = preferences;
        _pluginDirectory = pluginDirectory;
        _previous = previous;
        _shelf = shelf;
        _initialShelfEntry = shelfEntry;
        _chapterDescending = preferences?.Current.ChapterDescending ?? false;
        UpdateChapterSortLabel();
        ComicList.ItemsSource = _comics;
        SourcePicker.ItemsSource = catalog.Sources.Select(s => new SourceItem(s)).ToArray();
        SourcePicker.SelectedItem = SourcePicker.Items.Cast<SourceItem>().FirstOrDefault(s =>
            s.Source == previous?.Source || s.Source.Id == shelfEntry?.SourceId)
            ?? SourcePicker.Items.Cast<SourceItem>().FirstOrDefault();
        Loaded += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            UpdateSourceSettingsButton();
            if (previous is null && shelfEntry is null) await SearchAsync(false);
            else
            {
                _forceChapters = true;
                var initialComic = previous?.Comic ?? shelfEntry!.Comic;
                _comicIds.Add(initialComic.Id);
                _comics.Add(new OnlineComicItem(initialComic));
                ComicList.SelectedIndex = 0;
                if (Source is { } source) _ = LoadCoversAsync(source, _comics.ToArray(), (_coverCancellation = new()).Token);
            }
            if (catalog.Errors.Count > 0) Status.Text = "部分插件未加载：" + string.Join("；", catalog.Errors);
            SearchBox.Focus();
        };
    }

    public void FocusSearchOrFilter()
    {
        if (IsDetailVisible)
        {
            ChapterFilterBox.Focus();
            ChapterFilterBox.SelectAll();
        }
        else
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }

    internal void ToggleChapterOrder()
    {
        _chapterDescending = !_chapterDescending;
        UpdateChapterSortLabel();
        if (_preferences is not null)
        {
            _preferences.Update(current => current with { ChapterDescending = _chapterDescending });
            _ = _preferences.SaveAsync();
        }
        ShowChapters();
    }

    private void UpdateChapterSortLabel()
    {
        ChapterSortLabel.Text = _chapterDescending ? "倒序（最新优先）" : "正序（从首话起）";
    }

    private IComicSource? Source => (SourcePicker.SelectedItem as SourceItem)?.Source;

    private async Task SearchAsync(bool append)
    {
        if (Source is not { } source || _reading || _downloading) return;
        Cancel(ref _queryCancellation);
        var cancellation = _queryCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Cancel(ref _coverCancellation);
        var coverCancellation = _coverCancellation = new CancellationTokenSource();
        _queryBusy = true;
        if (!append)
        {
            Backdrop?.BeginView();
            StopBrowseScrollAnimation();
            ShowBrowse();
            _canLoadMore = false;
            _nextOffset = 0;
            _keyword = SearchBox.Text.Trim();
            _comics.Clear();
            _comicIds.Clear();
            ClearChapters();
        }
        _hasMore = false;
        MoreButton.Content = "加载更多";
        MoreButton.Visibility = Visibility.Collapsed;
        EmptyResults.Visibility = Visibility.Collapsed;
        ResultsTitle.Text = _keyword.Length == 0 ? "热门漫画" : $"搜索：{_keyword}";
        SetBusy();
        Status.Text = "正在获取漫画列表…";
        try
        {
            var result = await source.SearchAsync(_keyword, _nextOffset, 24, token);
            token.ThrowIfCancellationRequested();
            _nextOffset += result.Comics.Count;
            foreach (var comic in result.Comics)
                if (_comicIds.Add(comic.Id)) _comics.Add(new OnlineComicItem(comic));
            _hasMore = result.HasMore && result.Comics.Count > 0;
            _canLoadMore = _hasMore;
            MoreButton.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
            EmptyResults.Visibility = _comics.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Status.Text = _comics.Count == 0 ? "没有找到漫画，试试其他名称或繁体字。" : $"已显示 {_comics.Count} 本 · 选择漫画查看章节";
            _ = LoadCoversAsync(source, _comics.ToArray(), coverCancellation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
            {
                Status.Text = OnlineImageCache.DescribeError(exception);
                if (append) { MoreButton.Content = "重试加载"; MoreButton.Visibility = Visibility.Visible; }
            }
        }
        finally { if (_queryCancellation == cancellation) { _queryBusy = false; SetBusy(); } }
    }

    private async Task LoadCoversAsync(IComicSource source, OnlineComicItem[] items, CancellationToken token)
    {
        try
        {
            // Four concurrent cover downloads speed up browsing while keeping network headroom.
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                async (item, ct) =>
                {
                    try
                    {
                        if (item.Cover is not null) return;
                        if (_shelf is not null)
                        {
                            var savedCover = await OnlineShelfItem.LoadCoverAsync(_shelf.CoverPath(source.Id, item.Comic.Id));
                            if (savedCover is not null)
                            {
                                await Dispatcher.InvokeAsync(() => SetCover(item, savedCover, ct));
                                return;
                            }
                        }
                        if (!Uri.TryCreate(item.Comic.CoverUrl, UriKind.Absolute, out var uri)) return;
                        var page = new OnlinePage("cover", uri, 300, 420,
                            new Dictionary<string, string> { ["Referer"] = source.Website.ToString() });
                        using var document = new OnlineComicDocument(source.Id, item.Comic.Id, "cover", [page], _cache);
                        var rendered = await document.RenderAsync(
                            RenderRequest.FullPage(0, 320) with { Purpose = RenderPurpose.Thumbnail }, ct);
                        var image = WpfBitmapAdapter.ToBitmapSource(rendered);
                        await Dispatcher.InvokeAsync(() => SetCover(item, image, ct));
                        if (_shelf?.Find(source.Id, item.Comic.Id) is not null)
                            await _shelf.SaveCoverAsync(source.Id, item.Comic.Id, OnlineShelfItem.EncodeCover(image));
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { /* A missing cover does not block browsing. */ }
                });
        }
        catch (OperationCanceledException) { }
    }

    private async void Comic_Changed(object sender, SelectionChangedEventArgs e)
    {
        ClearChapters();
        if (Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item) return;
        StopBrowseScrollAnimation();
        var cancellation = _chapterCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _chapterBusy = true;
        BrowseSurface.Visibility = SearchToolbar.Visibility = Visibility.Collapsed;
        DetailSurface.Visibility = Visibility.Visible;
        DetailCover.DataContext = item;
        Backdrop?.BeginView();
        Backdrop?.Offer(item.Cover, preferred: true);
        ComicTitle.Text = item.Comic.Title;
        UpdateShelfButton();
        SetBusy();
        var saved = _shelf?.Find(source.Id, item.Comic.Id)?.Progress ?? _initialShelfEntry?.Progress;
        Status.Text = !_forceChapters && saved is not null
            ? $"正在续读《{item.Comic.Title}》…"
            : "正在获取章节…";
        try
        {
            var chapters = await _content.GetChaptersAsync(source, item.Comic.Id, token);
            token.ThrowIfCancellationRequested();
            _chapters = chapters;
            var groups = _chapters.Select(c => c.Group).Distinct().ToArray();
            GroupPicker.ItemsSource = groups.Select(g => new GroupItem(g, g switch { "chapter" => "连载章节", "book" => "单行本", _ => g })).ToArray();
            GroupPicker.DisplayMemberPath = "Name";
            GroupPicker.Visibility = groups.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            var previousChapter = _previous?.Chapters[_previous.ChapterIndex];
            GroupPicker.SelectedItem = GroupPicker.Items.Cast<GroupItem>().FirstOrDefault(g =>
                _previous?.Comic.Id == item.Comic.Id && _previous.Source == source && g.Id == previousChapter?.Group)
                ?? GroupPicker.Items.Cast<GroupItem>().FirstOrDefault(g => g.Id == saved?.Group)
                ?? GroupPicker.Items.Cast<GroupItem>().FirstOrDefault();
            ShowChapters();
            _chapterBusy = false;
            SetBusy();
            Status.Text = _chapters.Count == 0 ? "这个漫画暂时没有章节。" : $"共 {_chapters.Count} 个章节 · 双击章节或按回车开始阅读";
            if (!_forceChapters && saved is not null)
            {
                var resume = ShelfResume.Resolve(chapters, saved);
                ChapterList.SelectedItem = resume.Chapters[resume.Index];
                await ReadAsync();
            }
            _forceChapters = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_chapterCancellation == cancellation) { _chapterBusy = false; SetBusy(); } }
    }

    private void ClearChapters()
    {
        Cancel(ref _chapterCancellation);
        _chapterBusy = false;
        _chapters = [];
        ChapterList.ItemsSource = null;
        GroupPicker.ItemsSource = null;
        GroupPicker.Visibility = Visibility.Collapsed;
        ChapterCountBadge.Visibility = Visibility.Collapsed;
        ChapterFilterEmpty.Visibility = Visibility.Collapsed;
        _suppressChapterFilter = true;
        try
        {
            ChapterFilterBox.Clear();
            ChapterFilterClearButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _suppressChapterFilter = false;
        }
        ComicTitle.Text = "选择一本漫画";
        ReadButton.IsEnabled = false;
        UpdateShelfButton();
    }

    private void ShowChapters()
    {
        var group = (GroupPicker.SelectedItem as GroupItem)?.Id;
        var groupChapters = _chapters.Where(c => group is null || c.Group == group).ToArray();
        var ordered = _chapterDescending ? groupChapters.Reverse().ToArray() : groupChapters;
        var filter = ChapterFilterBox.Text.Trim();
        var visible = filter.Length == 0
            ? ordered
            : ordered.Where(c => c.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();

        ChapterList.ItemsSource = visible;
        ChapterFilterEmpty.Visibility = groupChapters.Length > 0 && visible.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        ChapterCountBadge.Visibility = groupChapters.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChapterCountText.Text = visible.Length == groupChapters.Length
            ? $"共 {groupChapters.Length} 话"
            : $"匹配 {visible.Length} / {groupChapters.Length} 话";

        var previousChapter = _previous?.Chapters[_previous.ChapterIndex];
        var saved = Source is { } source && ComicList.SelectedItem is OnlineComicItem item
            ? _shelf?.Find(source.Id, item.Comic.Id)?.Progress : null;
        ChapterList.SelectedItem = visible.FirstOrDefault(c => c.Id == (saved?.ChapterId ?? previousChapter?.Id))
            ?? visible.FirstOrDefault();
        if (ChapterList.SelectedItem is { } selected) ChapterList.ScrollIntoView(selected);
    }

    private async Task ReadAsync()
    {
        if (_reading || _downloading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item ||
            ChapterList.SelectedItem is not OnlineChapter chapter) return;
        Cancel(ref _pageCancellation);
        var cancellation = _pageCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _reading = true;
        SetBusy();
        Status.Text = $"正在打开《{chapter.Title}》…";
        Cancel(ref _coverCancellation);
        try
        {
            var pages = await _content.GetPagesAsync(source, item.Comic.Id, chapter.Id, token);
            var initialPage = ResumePage(source, item.Comic, chapter);
            initialPage = Math.Clamp(initialPage, 0, Math.Max(0, pages.Count - 1));
            // Decode the resumed page before navigating so access/format errors stay actionable here.
            using var preview = new OnlineComicDocument(source.Id, item.Comic.Id, chapter.Id, pages, _cache);
            await preview.RenderAsync(RenderRequest.FullPage(initialPage, 256), token);
            token.ThrowIfCancellationRequested();
            // Always keep natural chronological reading order for continuous next/prev chapter playback.
            var queue = _chapters.Where(c => c.Group == chapter.Group).ToArray();
            Selection = new OnlineSelection(source, item.Comic, queue, Array.IndexOf(queue, chapter), pages, initialPage);
            if (_shelf is not null && item.Cover is { } cover)
            {
                try { await _shelf.SaveCoverAsync(source.Id, item.Comic.Id, OnlineShelfItem.EncodeCover(cover)); }
                catch (IOException) { /* Reading remains available if the optional cover cannot be persisted. */ }
            }
            token.ThrowIfCancellationRequested();
            if (OpenSelectionAsync is not null) await OpenSelectionAsync(Selection);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_pageCancellation == cancellation) { _reading = false; SetBusy(); } }
    }

    private void SetBusy()
    {
        var busy = _queryBusy || _chapterBusy || _reading || _downloading;
        BusyBar.Visibility = CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SourcePicker.IsEnabled = SearchBox.IsEnabled = ComicList.IsEnabled = GroupPicker.IsEnabled = ChapterList.IsEnabled = !_reading && !_downloading;
        SearchButton.IsEnabled = PopularButton.IsEnabled = ChapterFilterBox.IsEnabled = ChapterSortButton.IsEnabled = !_reading && !_downloading;
        BackButton.IsEnabled = !_reading && !_addingToShelf;
        SourceSettingsButton.IsEnabled = !_reading && !_downloading;
        CancelButton.Content = _downloading ? "暂停下载" : "取消";
        MoreButton.IsEnabled = !_queryBusy && !_reading;
        MoreButton.Visibility = !_queryBusy && _canLoadMore ? Visibility.Visible : Visibility.Collapsed;
        ReadButton.IsEnabled = !_reading && !_downloading && !_chapterBusy && ChapterList.SelectedItem is OnlineChapter;
        DownloadButton.IsEnabled = DownloadGroupButton.IsEnabled = RemoveDownloadButton.IsEnabled = RefreshPagesButton.IsEnabled = ReadButton.IsEnabled;
        RefreshIndexButton.IsEnabled = !busy && ComicList.SelectedItem is OnlineComicItem;
        ReadButton.Content = Source is { } source && ComicList.SelectedItem is OnlineComicItem item &&
            ChapterList.SelectedItem is OnlineChapter chapter && _shelf?.Find(source.Id, item.Comic.Id)?.Progress?.ChapterId == chapter.Id
            ? "继续阅读" : "开始阅读";
        UpdateShelfButton();
    }

    private int ResumePage(IComicSource source, OnlineComic comic, OnlineChapter chapter)
    {
        var progress = _shelf?.Find(source.Id, comic.Id)?.Progress;
        if (progress?.ChapterId == chapter.Id && progress.Group == chapter.Group) return progress.PageIndex;
        if (_previous is { } previous && previous.Source.Id == source.Id && previous.Comic.Id == comic.Id &&
            previous.Chapters[previous.ChapterIndex].Id == chapter.Id) return previous.InitialPage;
        return 0;
    }

    private void UpdateShelfButton()
    {
        if (AddToShelfButton is null) return;
        var added = Source is { } source && ComicList.SelectedItem is OnlineComicItem item &&
            _shelf?.Find(source.Id, item.Comic.Id)?.IsOnShelf == true;
        AddToShelfButton.Content = added ? "已收藏（点击移出）" : "收藏到书架";
        AddToShelfButton.IsEnabled = _shelf is not null && Source is not null && ComicList.SelectedItem is OnlineComicItem
            && !_reading && !_addingToShelf;
    }

    private async void AddToShelf_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf is null || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item || _addingToShelf) return;
        _addingToShelf = true;
        UpdateShelfButton();
        try
        {
            var currentlyAdded = _shelf.Find(source.Id, item.Comic.Id)?.IsOnShelf == true;
            if (currentlyAdded)
            {
                await _shelf.SetOnShelfAsync(source.Id, item.Comic.Id, false);
                Status.Text = "已移出在线书架，阅读进度已保留。";
                return;
            }

            OnlineReadingProgress? progress = null;
            if (_previous is { } previous && previous.Source.Id == source.Id && previous.Comic.Id == item.Comic.Id)
            {
                var chapter = previous.Chapters[previous.ChapterIndex];
                progress = new(chapter.Id, chapter.Title, chapter.Group, previous.InitialPage, previous.Pages.Count, DateTimeOffset.UtcNow);
            }
            await _shelf.AddAsync(source.Id, source.Name, source.Website.ToString(), item.Comic, progress);
            Status.Text = "已加入书架，回到书库首页即可找到。";
            if (item.Cover is { } cover)
                await _shelf.SaveCoverAsync(source.Id, item.Comic.Id, OnlineShelfItem.EncodeCover(cover));
        }
        catch (Exception exception) { Status.Text = "更新书架失败：" + exception.Message; }
        finally { _addingToShelf = false; UpdateShelfButton(); }
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync(false);
    private async void More_Click(object sender, RoutedEventArgs e) => await SearchAsync(true);
    private async void Popular_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); await SearchAsync(false); }
    private async void Search_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(false); } }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        SearchClearButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
    private async void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
        if (_keyword.Length > 0) await SearchAsync(false);
    }

    private void ChapterSort_Click(object sender, RoutedEventArgs e) => ToggleChapterOrder();

    private void ChapterFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressChapterFilter) return;
        ChapterFilterClearButton.Visibility = string.IsNullOrEmpty(ChapterFilterBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        ShowChapters();
    }

    private void ChapterFilterBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(ChapterFilterBox.Text))
        {
            ChapterFilterBox.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ChapterList.SelectedItem is OnlineChapter)
        {
            e.Handled = true;
            _ = ReadAsync();
        }
    }

    private void ChapterFilterClear_Click(object sender, RoutedEventArgs e)
    {
        ChapterFilterBox.Clear();
        ChapterFilterBox.Focus();
    }

    private async void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        UpdateSourceSettingsButton();
        if (IsLoaded) await SearchAsync(false);
    }

    private void UpdateSourceSettingsButton()
    {
        if (SourceSettingsButton is not null)
            SourceSettingsButton.Visibility = Source is IConfigurableComicSource ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SourceSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_reading || _downloading || Source is not IConfigurableComicSource source) return;
        Cancel_Click(sender, e);
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP", "source-settings");
        var dialog = new SourceSettingsWindow(source, new SourceSettingsStore(directory)) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await SearchAsync(false);
    }

    private void Group_Changed(object sender, SelectionChangedEventArgs e) => ShowChapters();

    private async void Chapter_Changed(object sender, SelectionChangedEventArgs e)
    {
        SetBusy();
        DownloadStatus.Text = "离线章节不会被临时缓存清理";
        if (Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item || ChapterList.SelectedItem is not OnlineChapter chapter) return;
        try
        {
            var pages = await _content.ReadCachedPagesAsync(source, item.Comic.Id, chapter.Id, CancellationToken.None);
            if (Source == source && ComicList.SelectedItem == item && Equals(ChapterList.SelectedItem, chapter) && !_downloading && pages.Count > 0)
                DownloadStatus.Text = $"已离线保存 {pages.Count(_cache.IsDownloaded)}/{pages.Count} 页";
        }
        catch (Exception exception) { Status.Text = OnlineImageCache.DescribeError(exception); }
    }

    private async void Chapter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await ReadAsync(); }
    }

    private async void Read_Click(object sender, RoutedEventArgs e) => await ReadAsync();
    private async void Chapter_DoubleClick(object sender, MouseButtonEventArgs e) => await ReadAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            _downloadCancellation?.Cancel();
            Status.Text = "正在暂停，已下载的页会保留…";
            return;
        }
        Cancel(ref _queryCancellation); Cancel(ref _chapterCancellation); Cancel(ref _pageCancellation); Cancel(ref _coverCancellation);
        _queryBusy = _chapterBusy = _reading = false;
        Status.Text = "已取消，可以重新搜索或选择章节。";
        SetBusy();
    }

    private void Plugins_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_pluginDirectory);
        Process.Start(new ProcessStartInfo(_pluginDirectory) { UseShellExecute = true });
    }

    private void Website_Click(object sender, RoutedEventArgs e)
    {
        if (Source is { } source && source.Website.Scheme is "https" or "http")
            Process.Start(new ProcessStartInfo(source.Website.ToString()) { UseShellExecute = true });
    }

    public void Suspend()
    {
        _suspended = true;
        StopBrowseScrollAnimation();
        _downloadCancellation?.Cancel();
        Cancel(ref _queryCancellation); Cancel(ref _chapterCancellation); Cancel(ref _pageCancellation); Cancel(ref _coverCancellation);
        _queryBusy = _chapterBusy = _reading = false;
        SetBusy();
    }

    public void Resume()
    {
        _suspended = false;
        Backdrop?.Offer(IsDetailVisible ? (ComicList.SelectedItem as OnlineComicItem)?.Cover
            : _comics.FirstOrDefault(item => item.Cover is not null)?.Cover);
        if (_initialized && IsDetailVisible && _chapters.Count == 0 && ComicList.SelectedItem is not null)
        {
            _forceChapters = true;
            Comic_Changed(this, new SelectionChangedEventArgs(Selector.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));
        }
        else if (_initialized && IsDetailVisible) ShowChapters();
        if (Source is { } source)
        {
            Cancel(ref _coverCancellation);
            _ = LoadCoversAsync(source, _comics.ToArray(), (_coverCancellation = new()).Token);
        }
        SetBusy();
    }

    public void GoBack()
    {
        if (_reading || _addingToShelf) return;
        if (IsDetailVisible && _initialShelfEntry is null) ShowBrowse();
        else HomeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void ShowBrowse()
    {
        _downloadCancellation?.Cancel();
        ClearChapters();
        ComicList.SelectedItem = null;
        DetailSurface.Visibility = Visibility.Collapsed;
        BrowseSurface.Visibility = SearchToolbar.Visibility = Visibility.Visible;
        Status.Text = $"已显示 {_comics.Count} 本 · 点击封面阅读，或查看章节";
        _forceChapters = false;
        SetBusy();
    }

    private async void Browse_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_suspended && !IsDetailVisible && _hasMore && !_queryBusy && !_reading &&
            e.VerticalChange > 0 && e.OriginalSource is ScrollViewer scroll &&
            scroll.ScrollableHeight - scroll.VerticalOffset < 400)
            await SearchAsync(true);
    }

    private void ComicList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        var scroller = FindGamepadScrollViewer(ComicList);
        if (scroller is null || scroller.ScrollableHeight <= 0) return;

        const double speedMultiplier = 1.65;
        var current = scroller.VerticalOffset;
        var baseTarget = _isBrowseScrollAnimating ? _browseScrollTarget : current;
        var target = Math.Clamp(baseTarget - e.Delta * speedMultiplier, 0, scroller.ScrollableHeight);
        if (Math.Abs(target - current) < 0.5) return;

        _browseScrollStart = current;
        _browseScrollTarget = target;
        _browseScrollStartedAt = DateTime.UtcNow;
        var distance = Math.Abs(target - current);
        _browseScrollDuration = TimeSpan.FromMilliseconds(Math.Clamp(135 + distance * 0.16, 150, 250));

        if (!_isBrowseScrollAnimating)
        {
            _isBrowseScrollAnimating = true;
            CompositionTarget.Rendering += AnimateBrowseScroll;
        }
        e.Handled = true;
    }

    private void AnimateBrowseScroll(object? sender, EventArgs e)
    {
        var scroller = FindGamepadScrollViewer(ComicList);
        if (scroller is null)
        {
            StopBrowseScrollAnimation();
            return;
        }

        var progress = Math.Clamp(
            (DateTime.UtcNow - _browseScrollStartedAt).TotalMilliseconds / _browseScrollDuration.TotalMilliseconds, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);
        scroller.ScrollToVerticalOffset(_browseScrollStart + (_browseScrollTarget - _browseScrollStart) * eased);
        if (progress >= 1) StopBrowseScrollAnimation();
    }

    private void StopBrowseScrollAnimation()
    {
        if (!_isBrowseScrollAnimating) return;
        CompositionTarget.Rendering -= AnimateBrowseScroll;
        _isBrowseScrollAnimating = false;
    }

    private void Chapters_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OnlineComicItem item }) return;
        _forceChapters = true;
        ComicList.SelectedItem = item;
        e.Handled = true;
    }

    private void Comic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineComicItem item }) ComicList.SelectedItem = item;
    }

    private async void Download_Click(object sender, RoutedEventArgs e) => await DownloadAsync(false);
    private async void DownloadGroup_Click(object sender, RoutedEventArgs e) => await DownloadAsync(true);

    private async Task DownloadAsync(bool wholeGroup)
    {
        if (_reading || _downloading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item ||
            ChapterList.SelectedItem is not OnlineChapter chapter) return;
        var chapters = wholeGroup ? _chapters.Where(c => c.Group == chapter.Group).ToArray() : new[] { chapter };
        using var cancellation = new CancellationTokenSource();
        _downloadCancellation = cancellation;
        _downloading = true;
        Cancel(ref _coverCancellation);
        SetBusy();
        try
        {
            if (_shelf is not null) await _shelf.AddAsync(source.Id, source.Name, source.Website.ToString(), item.Comic);
            for (var index = 0; index < chapters.Length; index++)
            {
                var current = chapters[index];
                var position = index + 1;
                var progress = new Progress<(int Saved, int Total)>(value =>
                {
                    if (!_downloading || cancellation.IsCancellationRequested) return;
                    DownloadStatus.Text = $"{current.Title}：{value.Saved}/{value.Total} 页";
                    Status.Text = $"正在保存离线章节 {position}/{chapters.Length} · {current.Title} · {value.Saved}/{value.Total} 页";
                });
                await Task.Run(() => _content.DownloadChapterAsync(source, item.Comic.Id, current.Id, progress, cancellation.Token), cancellation.Token);
            }
            Status.Text = $"已保存 {chapters.Length} 个章节。可从书架离线阅读，下载不会被临时缓存清理。";
            DownloadStatus.Text = "下载完成 · 已保存在本机";
        }
        catch (OperationCanceledException) { Status.Text = "下载已暂停，点击下载会跳过已保存的页继续。"; }
        catch (Exception exception) { Status.Text = OnlineImageCache.DescribeError(exception) + " 已下载页保留，可稍后继续。"; }
        finally { _downloading = false; _downloadCancellation = null; SetBusy(); }
    }

    private async void RemoveDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_reading || _downloading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item ||
            ChapterList.SelectedItem is not OnlineChapter chapter) return;
        try
        {
            var pages = await _content.ReadCachedPagesAsync(source, item.Comic.Id, chapter.Id, CancellationToken.None);
            _cache.RemoveOffline(pages);
            DownloadStatus.Text = "本章离线下载已删除";
            Status.Text = "目录与阅读进度已保留；普通浏览缓存仍按 1 GB 上限自动清理。";
        }
        catch (Exception exception) { Status.Text = OnlineImageCache.DescribeError(exception); }
    }

    private async void RefreshPages_Click(object sender, RoutedEventArgs e)
    {
        if (_reading || _downloading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item ||
            ChapterList.SelectedItem is not OnlineChapter chapter) return;
        Cancel(ref _pageCancellation);
        var cancellation = _pageCancellation = new CancellationTokenSource();
        _reading = true;
        SetBusy();
        try
        {
            var pages = await _content.GetPagesAsync(source, item.Comic.Id, chapter.Id, cancellation.Token, refresh: true);
            cancellation.Token.ThrowIfCancellationRequested();
            DownloadStatus.Text = $"已离线保存 {pages.Count(_cache.IsDownloaded)}/{pages.Count} 页";
            Status.Text = "本章图片地址已更新，可以重新阅读或继续下载。";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_pageCancellation == cancellation) { _reading = false; SetBusy(); } }
    }

    private async void RefreshIndex_Click(object sender, RoutedEventArgs e)
    {
        if (_reading || _downloading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item) return;
        Cancel(ref _chapterCancellation);
        var cancellation = _chapterCancellation = new CancellationTokenSource();
        _chapterBusy = true;
        SetBusy();
        try
        {
            await _content.GetChaptersAsync(source, item.Comic.Id, cancellation.Token, refresh: true);
            cancellation.Token.ThrowIfCancellationRequested();
            _forceChapters = true;
            Comic_Changed(sender, new SelectionChangedEventArgs(Selector.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_chapterCancellation == cancellation) { _chapterBusy = false; SetBusy(); } }
    }

    private sealed record GroupItem(string Id, string Name) { public override string ToString() => Name; }
    private sealed record SourceItem(IComicSource Source)
    {
        public string Name => Source.Name;
        public override string ToString() => Name;
    }
}

public sealed class OnlineComicItem(OnlineComic comic) : ObservableObject
{
    private System.Windows.Media.Imaging.BitmapSource? _cover;
    public OnlineComic Comic { get; } = comic;
    public System.Windows.Media.Imaging.BitmapSource? Cover { get => _cover; set => SetProperty(ref _cover, value); }
}
