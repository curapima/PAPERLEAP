using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using PAPERLEAP;
using PAPERLEAP.Library;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.Web;

internal static class Program
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
    private static readonly string Output = Path.Combine(Root, "artifacts/online-library-qa");
    private static readonly string Data = Path.Combine(Output, "data-" + Guid.NewGuid().ToString("N"));
    private static int _checks;
    private static bool _komiicSearch;
    [STAThread]
    private static int Main(string[] args)
    {
        _komiicSearch = args.Contains("--komiic-search", StringComparer.Ordinal);
        Directory.CreateDirectory(Data);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var x = XElement.Load(Path.Combine(Root, "src/PAPERLEAP/App.xaml"));
        var ns = x.Name.Namespace;
        var resources = new XElement(ns + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), x.Element(ns + "Application.Resources")!.Elements());
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        var exit = 1;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await RunAsync();
                exit = 0;
                Console.WriteLine(_komiicSearch
                    ? "PASS: Komiic UI search for 海贼王"
                    : $"PASS: {_checks} UI checks; screenshots: {Output}");
            }
            catch (Exception e) { Console.WriteLine(e); }
            finally { app.Shutdown(); }
        });
        app.Run();
        return exit;
    }

    private static async Task RunAsync()
    {
        var fakeSource = new FakeSource();
        IComicSource source = _komiicSearch ? new KomiicSource() : fakeSource;
        using var catalog = new SourceCatalog([source, .. WebSources.Create()], Path.Combine(Data, "plugins"));
        using var cache = _komiicSearch
            ? new OnlineImageCache(Path.Combine(Data, "cache"))
            : new OnlineImageCache(Path.Combine(Data, "cache"), new ImageHandler());
        var shelf = new OnlineShelfStore(Path.Combine(Data, "shelf.json"));
        var window = new MainWindow { Width = 1240, Height = 860, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        Set(window, "_onlineShelf", shelf);
        Set(window, "_sourceCatalog", catalog);
        Set(window, "_onlineCache", cache);
        Set(window, "_onlineContent", new OnlineContentStore(cache));
        Set(window, "_readingHistory", new ReadingHistoryStore(Path.Combine(Data, "local-history.json")));
        var service = Get<LibraryService>(window, "_libraryService");
        Set(service, "_settingsPath", Path.Combine(Data, "libraries.json"));
        window.Show();
        await Task.Delay(150);
        Invoke(window, "OnlineButton_Click", window, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Get<OnlineLibraryView>(window, "_onlineBrowser") is not null, "browser mounted");
        var view = Get<OnlineLibraryView>(window, "_onlineBrowser");
        var list = Find<ListBox>(view, "ComicList");
        if (_komiicSearch)
        {
            Find<TextBox>(view, "SearchBox").Text = "海贼王";
            Click(view, "SearchButton");
            await Wait(() => !Get<bool>(view, "_queryBusy"), "Komiic search settled", TimeSpan.FromSeconds(60));
            if (list.Items.Count == 0) throw new InvalidDataException("Komiic returned no results for 海贼王.");
            Console.WriteLine($"Komiic search returned {list.Items.Count} results, first title: {((OnlineComicItem)list.Items[0]).Comic.Title}");
            Screenshot(window, "komiic-search-one-piece.png");
            window.Close();
            return;
        }
        await Wait(() => list.Items.Count == 24 && !Get<bool>(view, "_queryBusy"), "first page");
        await Wait(() => list.Items.Cast<OnlineComicItem>().All(i => i.Cover is not null), "covers loaded");
        Check(Find<ContentControl>(window, "OnlineSurface").Visibility == Visibility.Visible, "online uses main window");
        Check(Application.Current.Windows.Count == 1, "no online dialog");
        Screenshot(window, "01-cover-library.png");
        var picker = Find<ComboBox>(view, "SourcePicker");
        Check(picker.Items.Count == 9, "all eight additional source entries are available");
        picker.IsDropDownOpen = true;
        await Task.Delay(80);
        if (picker.Template.FindName("PART_Popup", picker) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement popup })
            Screenshot(popup, "05-additional-sources.png");
        else throw new Exception("Source picker popup missing");
        picker.IsDropDownOpen = false;

        fakeSource.FailNext = true;
        Click(view, "MoreButton");
        await Wait(() => !Get<bool>(view, "_queryBusy"), "failed pagination settles");
        Check(Find<Button>(view, "MoreButton").IsVisible, "failed page can retry");
        Check(list.Items.Count == 24, "failure preserves list");
        Click(view, "MoreButton");
        await Wait(() => list.Items.Count == 47 && !Get<bool>(view, "_queryBusy"), "duplicate boundary is deduplicated");
        Check(fakeSource.Offsets.SequenceEqual(new[] { 0, 24, 24 }), "retry keeps server offset");
        var scroll = Visual<ScrollViewer>(list)!;
        scroll.ScrollToVerticalOffset(350);
        await Task.Delay(60);
        var offset = scroll.VerticalOffset;
        Invoke(view, "Comic_Click", new Button { DataContext = list.Items[0] }, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Find<ListBox>(view, "ChapterList").Items.Count == 6 && !Get<bool>(view, "_chapterBusy"), "chapter directory");
        Check(view.IsDetailVisible && shelf.RecentBooks.Count == 0, "browsing does not create history");
        Screenshot(window, "02-chapter-directory.png");
        view.GoBack();
        await Task.Delay(70);
        Check(!view.IsDetailVisible && Math.Abs(scroll.VerticalOffset - offset) < 1, "back restores cover position");
        Invoke(view, "Comic_Click", new Button { DataContext = list.Items[0] }, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Find<Button>(view, "ReadButton").IsEnabled, "chapter ready to read");
        Click(view, "ReadButton");
        await Wait(() => Find<Grid>(window, "ReaderSurface").Visibility == Visibility.Visible && shelf.RecentBooks.Count == 1, "read without favorite");
        Check(shelf.Books.Count == 0, "reading is separate from favorites");
        Check(shelf.RecentBooks[0].Progress!.PageIndex == 0, "first-page progress recorded");
        var queries = fakeSource.Offsets.Count;
        Invoke(window, "LibraryButton_Click", window, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Find<ContentControl>(window, "OnlineSurface").Visibility == Visibility.Visible, "return from reader");
        Check(ReferenceEquals(Find<ContentControl>(window, "OnlineSurface").Content, view), "same browsing session retained");
        Check(fakeSource.Offsets.Count == queries && list.Items.Count == 47, "return does not refetch list");
        Check(view.IsDetailVisible, "reader returns to chapter page");
        view.GoBack();
        await Task.Delay(60);
        Check(Math.Abs(scroll.VerticalOffset - offset) < 1, "reader return preserves scroll");
        Invoke(view, "Comic_Click", new Button { DataContext = list.Items[0] }, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Find<Grid>(window, "ReaderSurface").Visibility == Visibility.Visible, "read comic auto-resumes");
        Invoke(window, "LibraryButton_Click", window, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => Find<ContentControl>(window, "OnlineSurface").Visibility == Visibility.Visible, "resume return");
        view.GoBack();
        Invoke(view, "Chapters_Click", new Button { DataContext = list.Items[0] }, new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => !Get<bool>(view, "_chapterBusy") && view.IsDetailVisible, "explicit chapter entry");
        Check(Find<Grid>(window, "ReaderSurface").Visibility == Visibility.Collapsed, "chapter action does not auto-read");
        Click(view, "AddToShelfButton");
        await Wait(() => shelf.Books.Count == 1, "favorite action");
        view.GoBack(); view.GoBack();
        await Wait(() => Find<Grid>(window, "LibrarySurface").Visibility == Visibility.Visible, "return home");
        await Task.Delay(200);
        Check(Find<ItemsControl>(window, "RecentReadingItems").Items.Count == 1, "history available on home");
        Screenshot(window, "03-home-history.png");
        Invoke(window, "OnlineButton_Click", window, new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(80);
        Check(list.Items.Count == 47, "home roundtrip retains library");
        fakeSource.SlowNext = true;
        Click(view, "MoreButton");
        await Wait(() => Get<bool>(view, "_queryBusy"), "append started");
        view.Suspend(); view.Resume();
        Check(Find<Button>(view, "MoreButton").IsVisible, "cancelled append retains retry");
        Click(view, "MoreButton");
        await Wait(() => list.Items.Count == 59 && !Get<bool>(view, "_queryBusy"), "cancelled append retries at same offset");
        Check(!Find<Button>(view, "MoreButton").IsVisible, "end of catalogue hides pagination");
        scroll.ScrollToTop();
        window.Width = 900; window.Height = 650;
        await Task.Delay(80);
        Screenshot(window, "04-compact-library.png");
        view.Suspend();
        window.Close();
        await Task.Delay(150);
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); _checks++; Console.WriteLine("OK " + message); }
    private static async Task Wait(Func<bool> check, string message, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(12));
        while (!check()) { if (DateTime.UtcNow > deadline) throw new TimeoutException(message); await Task.Delay(25); }
        Check(true, message);
    }
    private static T Find<T>(FrameworkElement e, string name) => (T)e.FindName(name);
    private static T Get<T>(object o, string name) => (T)o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(o)!;
    private static void Set(object o, string name, object value) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(o, value);
    private static object? Invoke(object o, string name, params object[] args) => o.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(o, args);
    private static void Click(FrameworkElement e, string name) => Find<Button>(e, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static T? Visual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T target) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) if (Visual<T>(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }
    private static void Screenshot(FrameworkElement window, string name)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Output, name)); png.Save(file);
    }

    private sealed class FakeSource : IComicSource
    {
        public string Id => "qa";
        public string Name => "演示漫画源";
        public Uri Website => new("https://example.test/");
        public List<int> Offsets { get; } = [];
        public bool FailNext { get; set; }
        public bool SlowNext { get; set; }
        public async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken token)
        {
            Offsets.Add(offset);
            var delay = SlowNext ? 1000 : 40; SlowNext = false;
            await Task.Delay(delay, token);
            if (FailNext) { FailNext = false; throw new HttpRequestException("测试：暂时无法连接，请重试"); }
            var titles = new[] { "山与海的来信", "夏日观测站", "星际漫游", "雨后的小镇", "向风而行", "森林夜话" };
            var items = Enumerable.Range(offset, Math.Min(limit, 60 - offset)).Select(i => new OnlineComic((i == 24 ? 23 : i).ToString(), titles[i % titles.Length] + " " + (i + 1), "https://example.test/cover/" + i)).ToArray();
            return new(items, offset + limit < 60);
        }
        public async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string id, CancellationToken token)
        { await Task.Delay(30, token); return Enumerable.Range(1, 6).Select(i => new OnlineChapter("ch" + i, $"第 {i:00} 话 · 新的旅程", "chapter")).ToArray(); }
        public Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comic, string chapter, CancellationToken token)
            => Task.FromResult<IReadOnlyList<OnlinePage>>(Enumerable.Range(0, 3).Select(i => new OnlinePage(i.ToString(), new Uri("https://example.test/page/" + i), 300, 420)).ToArray());
        public void Dispose() { }
    }
    private sealed class ImageHandler : HttpMessageHandler
    {
        private readonly byte[][] _images = Enumerable.Range(0, 6).Select(CreateImage).ToArray();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var id = int.Parse(request.RequestUri!.Segments.Last());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_images[id % 6]) });
        }
        private static byte[] CreateImage(int index)
        {
            var colors = new[] { "#CCD9CB", "#D9C8B5", "#C4CDDC", "#D9C8CA", "#D8D5BA", "#BFCFCC" };
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle((Brush)new BrushConverter().ConvertFrom(colors[index])!, null, new Rect(0, 0, 300, 420));
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), null, new Point(215, 130), 70, 70);
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(90, 50, 80, 70)), null, Geometry.Parse("M0,320 L130,150 300,350 300,420 0,420 Z"));
                var text = new FormattedText("PAPERLEAP\n\n样例漫画\n" + (index + 1), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Microsoft YaHei"), 23, Brushes.White, 1);
                dc.DrawText(text, new Point(28, 40));
            }
            var bitmap = new RenderTargetBitmap(300, 420, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream(); png.Save(stream); return stream.ToArray();
        }
    }
}
