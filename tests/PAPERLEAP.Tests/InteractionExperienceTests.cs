using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PAPERLEAP.Domain;
using PAPERLEAP.Library;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Tests;

public sealed class InteractionExperienceTests
{
    [Fact]
    public void UserPreferencesStore_PersistsSanitizesAndRecoversFromCorruption()
    {
        var folder = Path.Combine(Path.GetTempPath(), "paperleap-prefs-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "preferences.json");
        try
        {
            var store = new UserPreferencesStore(path);
            Assert.False(store.Current.EnhanceMonochrome);
            Assert.True(store.Current.ComicHd);
            store.Update(_ => new UserPreferences
            {
                ReaderMode = ReaderMode.SinglePage,
                FitMode = FitMode.FitWidth,
                RightToLeft = false,
                KeepCoverSingle = false,
                EnhanceMonochrome = true,
                ReaderTheme = ReaderTheme.Dark,
                FullScreenMarginPercent = 4.5,
                ChapterDescending = true,
                WindowWidth = 1440,
                WindowHeight = 900,
                WindowLeft = 100,
                WindowTop = 80,
                IsMaximized = true
            });
            store.Save();

            var reloaded = new UserPreferencesStore(path);
            Assert.Equal(ReaderMode.SinglePage, reloaded.Current.ReaderMode);
            Assert.Equal(FitMode.FitWidth, reloaded.Current.FitMode);
            Assert.False(reloaded.Current.RightToLeft);
            Assert.False(reloaded.Current.KeepCoverSingle);
            Assert.True(reloaded.Current.EnhanceMonochrome);
            Assert.False(reloaded.Current.ComicHd);
            Assert.Equal(ReaderTheme.Dark, reloaded.Current.ReaderTheme);
            Assert.Equal(4.5, reloaded.Current.FullScreenMarginPercent);
            Assert.True(reloaded.Current.ChapterDescending);
            Assert.Equal(1440, reloaded.Current.WindowWidth);
            Assert.Equal(900, reloaded.Current.WindowHeight);
            Assert.True(reloaded.Current.IsMaximized);

            // Invalid/out-of-range values are safely sanitized.
            var sanitized = new UserPreferences
            {
                ReaderMode = (ReaderMode)999,
                FitMode = (FitMode)999,
                ReaderTheme = (ReaderTheme)999,
                FullScreenMarginPercent = 999,
                WindowWidth = 120,
                WindowHeight = double.NaN,
                WindowLeft = double.PositiveInfinity
            }.Sanitize();
            Assert.Equal(ReaderMode.DoublePage, sanitized.ReaderMode);
            Assert.Equal(FitMode.FitPage, sanitized.FitMode);
            Assert.Equal(ReaderTheme.Light, sanitized.ReaderTheme);
            Assert.Equal(15, sanitized.FullScreenMarginPercent);
            File.WriteAllText(path, """{"FullScreenMargin":"Standard","RightToLeft":false}""");
            var migrated = new UserPreferencesStore(path);
            Assert.Equal(3, migrated.Current.FullScreenMarginPercent);
            Assert.False(migrated.Current.RightToLeft);
            migrated.Update(current => current with { FullScreenMarginPercent = 0 });
            migrated.Save();
            Assert.Equal(0, new UserPreferencesStore(path).Current.FullScreenMarginPercent);
            Assert.Null(sanitized.WindowWidth);
            Assert.Null(sanitized.WindowHeight);
            Assert.Null(sanitized.WindowLeft);

            // Corrupt JSON falls back cleanly to defaults.
            File.WriteAllText(path, "{ broken json");
            var recovered = new UserPreferencesStore(path);
            Assert.Equal(ReaderMode.DoublePage, recovered.Current.ReaderMode);
            Assert.Equal(ReaderTheme.Light, recovered.Current.ReaderTheme);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void LibraryItemViewModel_ProgressLabelIsValidChineseAndRaisesPropertyChanged()
    {
        var item = new LibraryItemViewModel
        {
            Name = "第 01 卷",
            FullPath = @"C:\Books\vol1.cbz",
            IsFolder = false
        };

        Assert.Equal("未读", item.ProgressLabel);
        Assert.False(item.HasProgress);
        Assert.DoesNotContain('\uFFFD', item.ProgressLabel);

        var changed = new List<string>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName!);

        item.Progress = new LocalReadingProgress(item.FullPath, 11, 50, DateTimeOffset.UtcNow);
        Assert.Equal("已读 12 / 50 页", item.ProgressLabel);
        Assert.True(item.HasProgress);
        Assert.Contains(nameof(LibraryItemViewModel.Progress), changed);
        Assert.Contains(nameof(LibraryItemViewModel.ProgressPercent), changed);
        Assert.Contains(nameof(LibraryItemViewModel.HasProgress), changed);
        Assert.Contains(nameof(LibraryItemViewModel.ProgressLabel), changed);

        item.Progress = null;
        Assert.Equal("未读", item.ProgressLabel);
        Assert.False(item.HasProgress);
    }

    [Fact]
    public void ReadingHistoryStore_RemoveAndClear_PersistCleanly()
    {
        var folder = Path.Combine(Path.GetTempPath(), "paperleap-hist-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "history.json");
        try
        {
            var bookA = Path.Combine(folder, "a.cbz");
            var bookB = Path.Combine(folder, "b.cbz");
            var store = new ReadingHistoryStore(path);
            store.Record(bookA, 5, 20);
            store.Record(bookB, 10, 30);
            store.Save();

            Assert.True(store.Remove(bookA));
            Assert.False(store.Remove(bookA));
            store.Save();

            var reloaded = new ReadingHistoryStore(path);
            Assert.Null(reloaded.Find(bookA));
            Assert.NotNull(reloaded.Find(bookB));
            Assert.Single(reloaded.RecentBooks);

            reloaded.Clear();
            reloaded.Save();
            Assert.Empty(new ReadingHistoryStore(path).RecentBooks);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public Task ReaderViewModel_PageLabelShowsSpreadRangeInDoublePageMode() =>
        ReaderResponsivenessTests.RunOnDispatcherAsync(async () =>
        {
            using var vm = new ReaderViewModel();
            await vm.OpenAsync(() => new SixPageDocument(), "测试漫画");
            Assert.Equal("测试漫画", vm.DisplayTitle);
            Assert.Equal("1 / 6", vm.PageLabel);

            vm.GoNext();
            Assert.Equal("2–3 / 6", vm.PageLabel);

            vm.ReaderMode = ReaderMode.SinglePage;
            Assert.Equal("2 / 6", vm.PageLabel);
        });

    [Fact]
    public Task ReaderShortcuts_WorkAfterToolbarInteractionAndSupportOverlaysAndThemes() =>
        WpfAppTestHost.RunAsync(async () =>
        {
            var window = new MainWindow();
            using var source = new HwndSource(new HwndSourceParameters("Interaction test")
                { WindowStyle = 0, Width = 1, Height = 1 });
            try
            {
                var reader = (ReaderViewModel)window.DataContext;
                await reader.OpenAsync(() => new SixPageDocument(), "交互测试");
                Invoke(window, "ShowReader");

                // Simulate keyboard event originating from a focused toolbar button (previously hijacked reading keys!).
                var singleBtn = (RadioButton)window.FindName("SinglePageOption");
                PressKeyFrom(singleBtn, Key.Left);
                Assert.Equal(1, reader.CurrentPage);

                // End / Home jump to last and first page
                PressKey(Key.End);
                Assert.Equal(5, reader.CurrentPage);
                PressKey(Key.Home);
                Assert.Equal(0, reader.CurrentPage);

                // M toggles Double -> Single -> Double
                PressKey(Key.M);
                Assert.Equal(ReaderMode.SinglePage, reader.ReaderMode);
                PressKey(Key.M);
                Assert.Equal(ReaderMode.DoublePage, reader.ReaderMode);

                // R toggles RTL, C toggles KeepCoverSingle
                PressKey(Key.R);
                Assert.False(reader.RightToLeft);
                PressKey(Key.R);
                Assert.True(reader.RightToLeft);
                PressKey(Key.C);
                Assert.False(reader.KeepCoverSingle);
                PressKey(Key.C);
                Assert.True(reader.KeepCoverSingle);

                var cover = reader.VisiblePages.Single();
                PressKey(Key.E);
                Assert.True(reader.EnhanceMonochrome);
                Assert.Same(cover, reader.VisiblePages.Single());
                PressKey(Key.E);
                Assert.False(reader.EnhanceMonochrome);
                PressKey(Key.I);
                Assert.Equal(ImageEnhancement.AiDenoise, reader.Enhancement);
                Assert.False(reader.EnhanceMonochrome);
                Assert.Same(cover, reader.VisiblePages.Single());
                PressKey(Key.I);
                Assert.Equal(ImageEnhancement.Original, reader.Enhancement);
                var enhancement = (ComboBox)window.FindName("EnhancementCombo");
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
                Assert.Equal(0, enhancement.SelectedIndex);
                PressKey(Key.H);
                Assert.Equal(ImageEnhancement.ComicHd, reader.Enhancement);
                Assert.Same(cover, reader.VisiblePages.Single());
                PressKey(Key.H);
                Assert.Equal(ImageEnhancement.Original, reader.Enhancement);
                enhancement.SelectedIndex = 3;
                Assert.Equal(ImageEnhancement.ComicHd, reader.Enhancement);
                enhancement.SelectedIndex = 2;
                Assert.Equal(ImageEnhancement.AiDenoise, reader.Enhancement);
                enhancement.SelectedIndex = 0;
                Assert.Equal(ImageEnhancement.Original, reader.Enhancement);

                // Zoom in + 0 resets zoom to 100%
                PressKey(Key.OemPlus);
                Assert.True(reader.Zoom > 1.0);
                PressKey(Key.D0);
                Assert.Equal(1.0, reader.Zoom, 6);

                // T cycles Light -> Sepia -> Dark -> Light and updates canvas brush
                Assert.Equal(ReaderTheme.Light, reader.Theme);
                PressKey(Key.T);
                Assert.Equal(ReaderTheme.Sepia, reader.Theme);
                PressKey(Key.T);
                Assert.Equal(ReaderTheme.Dark, reader.Theme);
                Assert.Equal(Color.FromRgb(0x18, 0x18, 0x1A), ((SolidColorBrush)window.Resources["ReaderCanvasBrush"]).Color);
                PressKey(Key.T);
                Assert.Equal(ReaderTheme.Light, reader.Theme);

                // G opens JumpPageOverlay, Esc closes it
                var jumpOverlay = (Grid)window.FindName("JumpPageOverlay");
                PressKey(Key.G);
                Assert.Equal(Visibility.Visible, jumpOverlay.Visibility);
                PressKey(Key.Escape);
                Assert.Equal(Visibility.Collapsed, jumpOverlay.Visibility);

                // B opens ReaderDrawerOverlay, Esc closes it
                var drawerOverlay = (Grid)window.FindName("ReaderDrawerOverlay");
                PressKey(Key.B);
                Assert.Equal(Visibility.Visible, drawerOverlay.Visibility);
                PressKey(Key.Escape);
                Assert.Equal(Visibility.Collapsed, drawerOverlay.Visibility);

                // F1 opens ShortcutsOverlay, Esc closes it
                var shortcutsOverlay = (Grid)window.FindName("ShortcutsOverlay");
                PressKey(Key.F1);
                Assert.Equal(Visibility.Visible, shortcutsOverlay.Visibility);
                PressKey(Key.Escape);
                Assert.Equal(Visibility.Collapsed, shortcutsOverlay.Visibility);

                // Fullscreen: shows context title group; clicking side while chrome is open dismisses chrome without turning page.
                var fsLeft = (FrameworkElement)window.FindName("FullscreenLeftGroup");
                var toolbar = (Border)window.FindName("TopToolbar");
                Invoke(window, "ToggleFullScreen");
                Assert.Equal(Visibility.Visible, fsLeft.Visibility);
                Invoke(window, "HandleReaderClick", 0.5);
                Assert.Equal(Visibility.Visible, toolbar.Visibility);
                var host = (Grid)window.FindName("ReaderHost");
                var settings = (Grid)window.FindName("ReaderSettingsOverlay");
                Assert.Equal(new Thickness(0), host.Margin);
                Invoke(window, "ReaderSettingsButton_Click", window, new RoutedEventArgs());
                Assert.Equal(Visibility.Visible, settings.Visibility);
                var viewport = (ScrollViewer)window.FindName("ReaderScrollViewer");
                viewport.Measure(new Size(1200, 800));
                viewport.Arrange(new Rect(0, 0, 1200, 800));
                var margin = (Slider)window.FindName("FullScreenMarginSlider");
                margin.Value = 7.5;
                Assert.Equal(new Thickness(12, 0, 0, 0), window.Resources["ReaderSpreadGap"]);
                Assert.Equal(new Thickness(60), host.Margin);
                PressKey(Key.H);
                Assert.Equal(ImageEnhancement.ComicHd, reader.Enhancement);
                Assert.Equal(new Thickness(60), host.Margin);
                PressKey(Key.I);
                Assert.Equal(ImageEnhancement.AiDenoise, reader.Enhancement);
                Assert.Equal(new Thickness(60), host.Margin);
                PressKey(Key.I);
                margin.Value = 0;
                Assert.Equal(new Thickness(0), host.Margin);
                PressKey(Key.Escape);
                Assert.Equal(Visibility.Collapsed, settings.Visibility);
                Assert.Equal(Visibility.Visible, fsLeft.Visibility);
                var pageBefore = reader.CurrentPage;
                Invoke(window, "HandleReaderClick", 0.1);
                Assert.Equal(pageBefore, reader.CurrentPage);
                Assert.False(toolbar.IsHitTestVisible);
                Invoke(window, "ToggleFullScreen");
                Assert.Equal(Visibility.Collapsed, fsLeft.Visibility);
                Assert.Equal(new Thickness(12), host.Margin);
                Assert.Equal(new Thickness(0), window.Resources["ReaderSpreadGap"]);
            }
            finally
            {
                window.Close();
            }

            void PressKey(Key key) => PressKeyFrom(window, key);
            void PressKeyFrom(UIElement target, Key key) => target.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
        });

    [Fact]
    public Task LibraryFilterAndSort_FiltersAndSortsInMemoryCorrectly() =>
        WpfAppTestHost.RunAsync(() =>
        {
            var window = new MainWindow();
            try
            {
                var now = DateTimeOffset.UtcNow;
                var items = new[]
                {
                    new LibraryItemViewModel { Name = "番外篇", FullPath = @"C:\m\extra", IsFolder = true, TypeLabel = "文件夹" },
                    new LibraryItemViewModel { Name = "第 01 卷", FullPath = @"C:\m\v1.cbz", IsFolder = false, TypeLabel = "CBZ", Progress = new(@"C:\m\v1.cbz", 10, 20, now.AddMinutes(-10)) },
                    new LibraryItemViewModel { Name = "第 02 卷", FullPath = @"C:\m\v2.cbz", IsFolder = false, TypeLabel = "CBZ", Progress = new(@"C:\m\v2.cbz", 1, 20, now) },
                    new LibraryItemViewModel { Name = "第 10 卷", FullPath = @"C:\m\v10.cbz", IsFolder = false, TypeLabel = "PDF" }
                };

                // Keyword filter
                var pdfOnly = window.FilterAndSortLibraryItems(items, "PDF", 0);
                Assert.Equal(["第 10 卷"], pdfOnly.Select(i => i.Name));

                // Recent-first sort puts v2 first, then v1
                var recent = window.FilterAndSortLibraryItems(items, "", 1);
                Assert.Equal("第 02 卷", recent[0].Name);
                Assert.Equal("第 01 卷", recent[1].Name);

                // Reverse name sort keeps folder first, then books descending (10 -> 2 -> 1)
                var desc = window.FilterAndSortLibraryItems(items, "", 2);
                Assert.Equal(["番外篇", "第 10 卷", "第 02 卷", "第 01 卷"], desc.Select(i => i.Name));

                // Unread only
                var unread = window.FilterAndSortLibraryItems(items, "", 3);
                Assert.Equal(["第 10 卷"], unread.Select(i => i.Name));
            }
            finally
            {
                window.Close();
            }

            return Task.CompletedTask;
        });

    [Fact]
    public Task OnlineLibraryView_SupportsChapterReverseSortAndFilterAndPersistsPreference() =>
        WpfAppTestHost.RunAsync(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "paperleap-online-ux-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var prefs = new UserPreferencesStore(Path.Combine(folder, "prefs.json"));
            using var catalog = new SourceCatalog([new StubChapterSource()], Path.Combine(folder, "plugins"));
            using var cache = new OnlineImageCache(Path.Combine(folder, "cache"));
            var shelf = new OnlineShelfStore(Path.Combine(folder, "shelf.json"));
            var entry = new OnlineShelfEntry("stub", "Stub", "https://example.test/",
                new OnlineComic("c1", "测试连载", ""), DateTimeOffset.UtcNow, false);
            var view = new OnlineLibraryView(catalog, cache, Path.Combine(folder, "plugins"),
                shelf: shelf, shelfEntry: entry, preferences: prefs);
            var host = new Window { Width = 1000, Height = 700, Content = view };
            try
            {
                host.Show();
                var list = (ListBox)view.FindName("ChapterList");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (list.Items.Count < 6 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20);
                }

                Assert.Equal(6, list.Items.Count);
                Assert.Equal("第 01 话", ((OnlineChapter)list.Items[0]).Title);

                // Toggle to descending order (newest first) and verify persisted preference
                view.ToggleChapterOrder();
                Assert.True(view.IsChapterDescending);
                Assert.Equal("第 06 话", ((OnlineChapter)list.Items[0]).Title);
                Assert.True(prefs.Current.ChapterDescending);

                // Filter chapters
                var filterBox = (TextBox)view.FindName("ChapterFilterBox");
                filterBox.Text = "04";
                Assert.Single(list.Items);
                Assert.Equal("第 04 话", ((OnlineChapter)list.Items[0]).Title);

                filterBox.Clear();
                Assert.Equal(6, list.Items.Count);
            }
            finally
            {
                view.Suspend();
                host.Close();
                try { Directory.Delete(folder, true); } catch (IOException) { }
            }
        });

    private static void Invoke(object target, string method, params object[] args) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private sealed class SixPageDocument : IPagedDocument
    {
        public string FilePath => "six-pages";
        public DocumentSnapshot Snapshot { get; } = new("six-pages", 0, DateTime.UnixEpoch,
            Enumerable.Range(0, 6).Select(i => new PageMetadata(i, new PageSize(600, 900))).ToArray());
        public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken token) =>
            Task.FromResult(new RenderedPage(4, 6, 16, new byte[96]));
        public void Dispose() { }
    }

    private sealed class StubChapterSource : IComicSource
    {
        public string Id => "stub";
        public string Name => "Stub";
        public Uri Website => new("https://example.test/");
        public Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken token) =>
            Task.FromResult(new ComicSearchResult([], false));
        public Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<OnlineChapter>>(
                Enumerable.Range(1, 6).Select(i => new OnlineChapter($"ch{i}", $"第 {i:D2} 话", "chapter")).ToArray());
        public Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<OnlinePage>>([]);
        public void Dispose() { }
    }
}
