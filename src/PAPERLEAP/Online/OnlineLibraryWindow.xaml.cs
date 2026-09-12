using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Online;

public sealed record OnlineSelection(IComicSource Source, OnlineComic Comic,
    IReadOnlyList<OnlineChapter> Chapters, int ChapterIndex, IReadOnlyList<OnlinePage> Pages, int InitialPage = 0);

public partial class OnlineLibraryWindow : Window
{
    private readonly OnlineImageCache _cache;
    private readonly string _pluginDirectory;
    private readonly OnlineSelection? _previous;
    private readonly OnlineShelfStore? _shelf;
    private readonly OnlineShelfEntry? _initialShelfEntry;
    private bool _addingToShelf;
    private readonly ObservableCollection<OnlineComicItem> _comics = [];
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

    public OnlineLibraryWindow(SourceCatalog catalog, OnlineImageCache cache, string pluginDirectory,
        OnlineSelection? previous = null, OnlineShelfStore? shelf = null, OnlineShelfEntry? shelfEntry = null)
    {
        InitializeComponent();
        _cache = cache;
        _pluginDirectory = pluginDirectory;
        _previous = previous;
        _shelf = shelf;
        _initialShelfEntry = shelfEntry;
        ComicList.ItemsSource = _comics;
        SourcePicker.ItemsSource = catalog.Sources.Select(s => new SourceItem(s)).ToArray();
        SourcePicker.SelectedItem = SourcePicker.Items.Cast<SourceItem>().FirstOrDefault(s =>
            s.Source == previous?.Source || s.Source.Id == shelfEntry?.SourceId)
            ?? SourcePicker.Items.Cast<SourceItem>().FirstOrDefault();
        Loaded += async (_, _) =>
        {
            UpdateSourceSettingsButton();
            if (previous is null && shelfEntry is null) await SearchAsync(false);
            else
            {
                _comics.Add(new OnlineComicItem(previous?.Comic ?? shelfEntry!.Comic));
                ComicList.SelectedIndex = 0;
                if (Source is { } source) _ = LoadCoversAsync(source, _comics.ToArray(), (_coverCancellation = new()).Token);
            }
            if (catalog.Errors.Count > 0) Status.Text = "部分插件未加载：" + string.Join("；", catalog.Errors);
            SearchBox.Focus();
        };
    }

    private IComicSource? Source => (SourcePicker.SelectedItem as SourceItem)?.Source;

    private async Task SearchAsync(bool append)
    {
        if (Source is not { } source || _reading) return;
        Cancel(ref _queryCancellation);
        var cancellation = _queryCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Cancel(ref _coverCancellation);
        var coverCancellation = _coverCancellation = new CancellationTokenSource();
        _queryBusy = true;
        if (!append)
        {
            _keyword = SearchBox.Text.Trim();
            _comics.Clear();
            ClearChapters();
        }
        MoreButton.Visibility = Visibility.Collapsed;
        ResultsTitle.Text = _keyword.Length == 0 ? "热门漫画" : $"搜索：{_keyword}";
        SetBusy();
        Status.Text = "正在获取漫画列表…";
        try
        {
            var result = await source.SearchAsync(_keyword, _comics.Count, 20, token);
            token.ThrowIfCancellationRequested();
            foreach (var comic in result.Comics) _comics.Add(new OnlineComicItem(comic));
            MoreButton.Visibility = result.HasMore ? Visibility.Visible : Visibility.Collapsed;
            Status.Text = _comics.Count == 0 ? "没有找到漫画，试试其他名称或繁体字。" : $"已显示 {_comics.Count} 本 · 选择漫画查看章节";
            _ = LoadCoversAsync(source, _comics.ToArray(), coverCancellation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_queryCancellation == cancellation) { _queryBusy = false; SetBusy(); } }
    }

    private async Task LoadCoversAsync(IComicSource source, OnlineComicItem[] items, CancellationToken token)
    {
        try
        {
            // Two covers at a time leave capacity for chapter pages.
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
                async (item, ct) =>
                {
                    try
                    {
                        if (item.Cover is not null || !Uri.TryCreate(item.Comic.CoverUrl, UriKind.Absolute, out var uri)) return;
                        var page = new OnlinePage("cover", uri, 300, 420,
                            new Dictionary<string, string> { ["Referer"] = source.Website.ToString() });
                        using var document = new OnlineComicDocument(source.Id, item.Comic.Id, "cover", [page], _cache);
                        var rendered = await document.RenderAsync(RenderRequest.FullPage(0, 160), ct);
                        var image = WpfBitmapAdapter.ToBitmapSource(rendered);
                        await Dispatcher.InvokeAsync(() => { if (!ct.IsCancellationRequested) item.Cover = image; });
                        if (_shelf?.Find(source.Id, item.Comic.Id)?.IsOnShelf == true)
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
        var cancellation = _chapterCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _chapterBusy = true;
        ComicTitle.Text = item.Comic.Title;
        UpdateShelfButton();
        SetBusy();
        Status.Text = "正在获取章节…";
        try
        {
            var chapters = await source.GetChaptersAsync(item.Comic.Id, token);
            token.ThrowIfCancellationRequested();
            _chapters = chapters;
            var groups = _chapters.Select(c => c.Group).Distinct().ToArray();
            GroupPicker.ItemsSource = groups.Select(g => new GroupItem(g, g switch { "chapter" => "连载章节", "book" => "单行本", _ => g })).ToArray();
            GroupPicker.DisplayMemberPath = "Name";
            GroupPicker.Visibility = groups.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            var previousChapter = _previous?.Chapters[_previous.ChapterIndex];
            var saved = _shelf?.Find(source.Id, item.Comic.Id)?.Progress ?? _initialShelfEntry?.Progress;
            GroupPicker.SelectedItem = GroupPicker.Items.Cast<GroupItem>().FirstOrDefault(g =>
                _previous?.Comic.Id == item.Comic.Id && _previous.Source == source && g.Id == previousChapter?.Group)
                ?? GroupPicker.Items.Cast<GroupItem>().FirstOrDefault(g => g.Id == saved?.Group)
                ?? GroupPicker.Items.Cast<GroupItem>().FirstOrDefault();
            ShowChapters();
            Status.Text = _chapters.Count == 0 ? "这个漫画暂时没有章节。" : $"共 {_chapters.Count} 个章节 · 双击章节开始阅读";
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
        ComicTitle.Text = "选择一本漫画";
        ReadButton.IsEnabled = false;
        UpdateShelfButton();
    }

    private void ShowChapters()
    {
        var group = (GroupPicker.SelectedItem as GroupItem)?.Id;
        var chapters = _chapters.Where(c => group is null || c.Group == group).ToArray();
        ChapterList.ItemsSource = chapters;
        var previousChapter = _previous?.Chapters[_previous.ChapterIndex];
        var saved = Source is { } source && ComicList.SelectedItem is OnlineComicItem item
            ? _shelf?.Find(source.Id, item.Comic.Id)?.Progress : null;
        ChapterList.SelectedItem = chapters.FirstOrDefault(c => c.Id == (saved?.ChapterId ?? previousChapter?.Id)) ?? chapters.FirstOrDefault();
    }

    private async Task ReadAsync()
    {
        if (_reading || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item ||
            ChapterList.SelectedItem is not OnlineChapter chapter) return;
        Cancel(ref _pageCancellation);
        var cancellation = _pageCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _reading = true;
        SetBusy();
        Status.Text = "正在打开章节…";
        Cancel(ref _coverCancellation);
        try
        {
            var pages = await source.GetPagesAsync(item.Comic.Id, chapter.Id, token);
            var initialPage = ResumePage(source, item.Comic, chapter);
            initialPage = Math.Clamp(initialPage, 0, Math.Max(0, pages.Count - 1));
            // Decode the first page before closing the browser so access/format errors stay actionable here.
            using var preview = new OnlineComicDocument(source.Id, item.Comic.Id, chapter.Id, pages, _cache);
            await preview.RenderAsync(RenderRequest.FullPage(initialPage, 256), token);
            token.ThrowIfCancellationRequested();
            var queue = _chapters.Where(c => c.Group == chapter.Group).ToArray();
            Selection = new OnlineSelection(source, item.Comic, queue, Array.IndexOf(queue, chapter), pages, initialPage);
            DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) Status.Text = OnlineImageCache.DescribeError(exception); }
        finally { if (_pageCancellation == cancellation) { _reading = false; SetBusy(); } }
    }

    private void SetBusy()
    {
        var busy = _queryBusy || _chapterBusy || _reading;
        BusyBar.Visibility = CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SourcePicker.IsEnabled = SearchBox.IsEnabled = ComicList.IsEnabled = GroupPicker.IsEnabled = !_reading;
        SourceSettingsButton.IsEnabled = !_reading;
        MoreButton.IsEnabled = !_queryBusy && !_reading;
        ReadButton.IsEnabled = !_reading && !_chapterBusy && ChapterList.SelectedItem is OnlineChapter;
        ReadButton.Content = Source is { } source && ComicList.SelectedItem is OnlineComicItem item &&
            ChapterList.SelectedItem is OnlineChapter chapter && ResumePage(source, item.Comic, chapter) > 0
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
        AddToShelfButton.Content = added ? "已加入书架" : "加入书架";
        AddToShelfButton.IsEnabled = _shelf is not null && Source is not null && ComicList.SelectedItem is OnlineComicItem
            && !added && !_reading && !_addingToShelf;
    }

    private async void AddToShelf_Click(object sender, RoutedEventArgs e)
    {
        if (_shelf is null || Source is not { } source || ComicList.SelectedItem is not OnlineComicItem item || _addingToShelf) return;
        _addingToShelf = true;
        UpdateShelfButton();
        try
        {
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
        catch (Exception exception) { Status.Text = "保存书架失败：" + exception.Message; }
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
        if (_reading || Source is not IConfigurableComicSource source) return;
        Cancel_Click(sender, e);
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP", "source-settings");
        var dialog = new SourceSettingsWindow(source, new SourceSettingsStore(directory)) { Owner = this };
        if (dialog.ShowDialog() == true) await SearchAsync(false);
    }
    private void Group_Changed(object sender, SelectionChangedEventArgs e) => ShowChapters();
    private void Chapter_Changed(object sender, SelectionChangedEventArgs e) => SetBusy();
    private async void Read_Click(object sender, RoutedEventArgs e) => await ReadAsync();
    private async void Chapter_DoubleClick(object sender, MouseButtonEventArgs e) => await ReadAsync();
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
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
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        Cancel(ref _queryCancellation); Cancel(ref _chapterCancellation); Cancel(ref _pageCancellation); Cancel(ref _coverCancellation);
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
