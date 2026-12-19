using System.Windows.Threading;
using System.Collections.Concurrent;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PAPERLEAP.Domain;
using PAPERLEAP.Input;
using PAPERLEAP.Rendering;
using PAPERLEAP.ViewModels;

namespace PAPERLEAP.Tests;

public sealed class ReaderResponsivenessTests
{
    [Fact]
    public Task ResolvedGeometry_KeepsNaturalSizeAndSettlesAfterOneCorrection() => RunOnDispatcherAsync(async () =>
    {
        using var reader = new ReaderViewModel();
        await reader.OpenAsync(() => new ResolvingDocument(), "test");
        var slot = reader.VisiblePages[0];
        var changed = await reader.RenderVisibleAsync(new Dictionary<PageSlotViewModel, int> { [slot] = 256 },
            reader.BeginRenderPass());
        Assert.True(changed);
        Assert.Equal(new PageSize(1200, 800), slot.PageSize);
        Assert.False(await reader.RenderVisibleAsync(new Dictionary<PageSlotViewModel, int> { [slot] = 512 },
            reader.BeginRenderPass()));
    });

    [Fact]
    public Task FailedPage_CanRetryWithoutLeavingLoadingAnimationRunning() => RunOnDispatcherAsync(async () =>
    {
        using var reader = new ReaderViewModel();
        await reader.OpenAsync(() => new ResolvingDocument(failFirst: true), "test");
        var slot = reader.VisiblePages[0];
        var widths = new Dictionary<PageSlotViewModel, int> { [slot] = 256 };
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.RenderVisibleAsync(widths, reader.BeginRenderPass()));
        Assert.NotNull(slot.LoadError);
        Assert.False(slot.IsLoading);
        await reader.RenderVisibleAsync(widths, reader.BeginRenderPass());
        Assert.Null(slot.LoadError);
        Assert.NotNull(slot.Image);
        Assert.False(slot.IsLoading);
    });

    [Fact]
    public Task KeyboardNavigation_StartsAnimationWhileLoadingAndLatestInputWins() => WpfAppTestHost.RunAsync(async () =>
    {
        // Shared WPF Application initialized by WpfAppTestHost.

        var window = new MainWindow();
        using var source = new HwndSource(new HwndSourceParameters("Reader input regression")
            { WindowStyle = 0, Width = 1, Height = 1 });
        try
        {
            // Exercise the actual cover template: fill must follow the saved percentage.
            var card = (FrameworkElement)((DataTemplate)window.FindResource("LibraryItemTemplate")).LoadContent();
            card.DataContext = new PAPERLEAP.Library.LibraryItemViewModel
            {
                Name = "test", FullPath = "test.pdf", IsFolder = false,
                Progress = new("test.pdf", 41, 100, DateTimeOffset.UtcNow)
            };
            card.Measure(new Size(200, 340));
            card.Arrange(new Rect(0, 0, 200, 340));
            card.UpdateLayout();
            var bar = FindVisual<ProgressBar>(card)!;
            Assert.NotNull(bar);
            Assert.Equal(42, bar.Value);
            var track = (FrameworkElement)bar.Template.FindName("PART_Track", bar);
            var indicator = (FrameworkElement)bar.Template.FindName("PART_Indicator", bar);
            Assert.True(track.ActualWidth > 0);
            Assert.Equal(track.ActualWidth * 0.42, indicator.ActualWidth, 1);
            bar.Value = 100;
            card.UpdateLayout();
            Assert.Equal(track.ActualWidth, indicator.ActualWidth, 1);
            bar.Value = 0;
            card.UpdateLayout();
            Assert.Equal(0, indicator.ActualWidth);

            var reader = (ReaderViewModel)window.DataContext;
            var documents = new List<DelayedDocument>();
            await reader.OpenAsync(() =>
            {
                var document = new DelayedDocument();
                documents.Add(document);
                return document;
            }, "test");
            // Fullscreen chrome must expose the same working toolbar without reserving page space.
            void InvokeWindow(string name, params object[] args) => typeof(MainWindow)
                .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
            var toolbar = (Border)window.FindName("TopToolbar");
            var toolbarRow = (RowDefinition)window.FindName("ToolbarRow");
            InvokeWindow("ShowReader");
            InvokeWindow("ToggleFullScreen");
            Assert.Equal(Visibility.Collapsed, toolbar.Visibility);
            InvokeWindow("SetReaderChromeVisible", true, false);
            Assert.Equal(Visibility.Visible, toolbar.Visibility);
            Assert.True(toolbar.IsHitTestVisible);
            Assert.Equal(3, Grid.GetRowSpan(toolbar));
            Assert.Equal(0, toolbarRow.Height.Value);
            var zoomBefore = reader.Zoom;
            InvokeWindow("ZoomInButton_Click", window, new RoutedEventArgs());
            Assert.True(reader.Zoom > zoomBefore);
            InvokeWindow("ShowReader");
            Assert.Equal(0, toolbarRow.Height.Value);
            InvokeWindow("SetReaderChromeVisible", false, false);
            Assert.False(toolbar.IsHitTestVisible);
            InvokeWindow("SetReaderChromeVisible", true, false);
            InvokeWindow("ToggleFullScreen");
            Assert.Equal(Visibility.Visible, toolbar.Visibility);
            Assert.Equal(1, toolbar.Opacity);
            Assert.Equal(1, Grid.GetRowSpan(toolbar));
            Assert.Equal(98, toolbarRow.Height.Value);
            reader.Zoom = zoomBefore;
            PressNext();
            var abandonedSlots = reader.VisiblePages.ToArray();
            var currentPages = (ItemsControl)window.FindName("CurrentPages");
            var transform = (TranslateTransform)window.FindName("CurrentTransform");
            Assert.Equal(1, reader.CurrentPage);
            Assert.Equal(1, currentPages.Opacity);
            Assert.True(transform.HasAnimatedProperties);
            Assert.All(abandonedSlots, slot => Assert.True(slot.DisplayWidth > 0));
            await documents[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.All(abandonedSlots, slot => Assert.Null(slot.Image));

            PressNext();
            Assert.Equal(3, reader.CurrentPage);
            // Pump real WPF dispatcher continuations until the new spread is displayed.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (reader.VisiblePages.Any(page => page.Image is null))
                await Task.Delay(5, deadline.Token);
            Assert.All(abandonedSlots, slot => Assert.Null(slot.Image));
            Assert.True(documents[0].Cancelled > 0);

            await reader.OpenAsync(() => new SnapshotOnlyDocument(), "directions");
            reader.ReaderMode = ReaderMode.SinglePage;
            var outgoing = (ItemsControl)window.FindName("OutgoingPages");
            var outgoingTransform = (TranslateTransform)window.FindName("OutgoingTransform");
            foreach (var rtl in new[] { false, true })
            {
                reader.RightToLeft = rtl;
                foreach (var left in new[] { false, true })
                {
                    reader.GoToPage(2);
                    PressKey(left ? Key.Left : Key.Right);
                    AssertTurn(left, rtl);
                    InvokeWindow("FinishSlideAnimation");
                    Assert.Equal(0, transform.X);
                    Assert.Equal(Visibility.Collapsed, outgoing.Visibility);

                    reader.GoToPage(2);
                    InvokeWindow("HandleReaderClick", left ? 0.1 : 0.9);
                    AssertTurn(left, rtl);

                    reader.GoToPage(2);
                    InvokeWindow("HandleGamepadCommand", left ? GamepadCommand.Left : GamepadCommand.Right);
                    AssertTurn(left, rtl);
                }
                reader.GoToPage(2);
                InvokeWindow("HandleGamepadCommand", GamepadCommand.Next);
                Assert.Equal(3, reader.CurrentPage);
                InvokeWindow("HandleGamepadCommand", GamepadCommand.Previous);
                Assert.Equal(2, reader.CurrentPage);
                InvokeWindow("HandleGamepadCommand", GamepadCommand.Confirm);
                Assert.Equal(3, reader.CurrentPage);

                // An inactive window must ignore a connected controller's input.
                Assert.False(window.IsActive);
                InvokeWindow("ProcessGamepadSample", 0, default(GamepadState));
                InvokeWindow("ProcessGamepadSample", 0, new GamepadState(GamepadButtons.RightShoulder));
                Assert.Equal(3, reader.CurrentPage);
                reader.GoToPage(2);
                PressKey(Key.PageDown);
                Assert.Equal(3, reader.CurrentPage);
                PressKey(Key.PageUp);
                Assert.Equal(2, reader.CurrentPage);
                PressKey(Key.Space);
                Assert.Equal(3, reader.CurrentPage);

                reader.GoToPage(2);
                Assert.True(ScrollReader(-120).Handled);
                Assert.Equal(3, reader.CurrentPage);
                var wheelStart = (double)transform.GetAnimationBaseValue(TranslateTransform.XProperty);
                Assert.True(rtl ? wheelStart < 0 : wheelStart > 0);
                Assert.True(ScrollReader(-120).Handled);
                Assert.Equal(3, reader.CurrentPage); // A burst must not skip another page.
                Assert.True(ScrollReader(120).Handled);
                Assert.Equal(2, reader.CurrentPage); // Reversing responds immediately.
                Assert.False(ScrollReader(0).Handled);
            }
            InvokeWindow("ToggleFullScreen");

            var pageBeforeCenterClick = reader.CurrentPage;
            InvokeWindow("HandleReaderClick", 0.5);
            Assert.Equal(pageBeforeCenterClick, reader.CurrentPage);
            Assert.Equal(Visibility.Visible, toolbar.Visibility);
            InvokeWindow("ToggleFullScreen");

            var gamepadZoom = reader.Zoom;
            InvokeWindow("HandleGamepadCommand", GamepadCommand.ZoomIn);
            Assert.True(reader.Zoom > gamepadZoom);
            InvokeWindow("HandleGamepadCommand", GamepadCommand.ZoomOut);
            Assert.Equal(gamepadZoom, reader.Zoom, 6);
            InvokeWindow("HandleGamepadCommand", GamepadCommand.ReaderMode);
            Assert.Equal(ReaderMode.DoublePage, reader.ReaderMode);
            Assert.True(((RadioButton)window.FindName("DoublePageOption")).IsChecked);
            InvokeWindow("HandleGamepadCommand", GamepadCommand.FullScreen);
            Assert.Equal(Visibility.Collapsed, toolbar.Visibility);
            InvokeWindow("HandleGamepadCommand", GamepadCommand.Toolbar);
            Assert.Equal(Visibility.Visible, toolbar.Visibility);
            InvokeWindow("HandleGamepadCommand", GamepadCommand.Back);
            Assert.Equal(Visibility.Visible, window.FindName("TitleBar") is UIElement titleBar ? titleBar.Visibility : Visibility.Collapsed);

            void AssertTurn(bool left, bool rtl)
            {
                Assert.Equal(left == rtl ? 3 : 1, reader.CurrentPage);
                // Incoming pages originate on the requested side in both reading orders.
                var start = (double)transform.GetAnimationBaseValue(TranslateTransform.XProperty);
                Assert.True(left ? start < 0 : start > 0);
                Assert.True(transform.HasAnimatedProperties);
                Assert.True(outgoingTransform.HasAnimatedProperties);
                Assert.Equal(Visibility.Visible, outgoing.Visibility);
                Assert.Equal(2, Assert.Single(outgoing.Items.Cast<PageSlotViewModel>()).PageIndex);
            }
        }
        finally
        {
            window.Close();

        }

        void PressNext() => PressKey(Key.Left);
        MouseWheelEventArgs ScrollReader(int delta)
        {
            var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            ((ScrollViewer)window.FindName("ReaderScrollViewer")).RaiseEvent(args);
            return args;
        }
        void PressKey(Key key) => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source,
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    });

    [Fact]
    public Task NavigationAndPrefetch_DoNotReadBlockingMetadataOnUiThread() => RunOnDispatcherAsync(async () =>
    {
        using var reader = new ReaderViewModel();
        await reader.OpenAsync(() => new SnapshotOnlyDocument(), "test");
        reader.GoNext();
        Assert.Equal(1, reader.CurrentPage);
        var settings = new PageLayoutSettings(1200, 740, FitMode.FitPage, 1, 1.25);
        var sizes = settings.Calculate(reader.VisiblePages.Select(page => page.PageSize).ToArray());
        var widths = reader.VisiblePages.Select((page, i) => (page, sizes[i].PixelWidth))
            .ToDictionary(pair => pair.page, pair => pair.PixelWidth);
        await reader.RenderVisibleAsync(widths, reader.BeginRenderPass(), settings);
        Assert.All(reader.VisiblePages, page => Assert.True(page.Image?.IsFrozen));
        reader.GoPrevious();
        Assert.Equal(0, reader.CurrentPage);
        reader.GoToPage(4);
        Assert.Equal(3, reader.CurrentPage);
    });

    [Theory]
    [InlineData(1440, 900, 2, 900)]
    [InlineData(1000, 900, 1.25, 741)]
    [InlineData(1001, 900, 1, 741.75)]
    public void FullScreenFit_ReservesGapOnlyBetweenPages(double width, double height, double dpi, double expectedHeight)
    {
        var settings = new PageLayoutSettings(width, height, FitMode.FitPage, 1, dpi, IsFullScreen: true);
        var page = new PageSize(600, 900);
        Assert.Equal(height, settings.Calculate([page])[0].Height);
        var spread = settings.Calculate([page, page]);
        Assert.All(spread, size => Assert.Equal(expectedHeight, size.Height, 6));
        Assert.True(spread.Sum(size => size.Width) + 12 <= width);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public Task CoverPrefetch_UsesNextSpreadGeometryAndHitsForegroundCache(double dpi) => RunOnDispatcherAsync(async () =>
    {
        // A single cover is wider than the two-page spread. Reusing its height,
        // especially after 128px bucketing, used to prefetch the wrong cache key.
        var settings = new PageLayoutSettings(1000, 900, FitMode.FitPage, 1, dpi);
        var page = new PageSize(600, 900);
        var cover = settings.Calculate([page]);
        var next = settings.Calculate([page, page]);
        Assert.True(cover[0].PixelWidth > next[0].PixelWidth);
        using var reader = new ReaderViewModel();
        var documents = new List<SnapshotOnlyDocument>();
        await reader.OpenAsync(() =>
        {
            var document = new SnapshotOnlyDocument();
            documents.Add(document);
            return document;
        }, "test");
        await RenderSpread();
        var renderer = (PageRenderService)typeof(ReaderViewModel)
            .GetField("_renderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reader)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (renderer.CacheStatistics.Count < 3) await Task.Delay(5, deadline.Token);
        reader.GoNext();
        await RenderSpread();
        Assert.Contains("命中 2", reader.StatusText);
        Assert.Single(documents[0].RenderedPages); // only the original cover used the foreground backend
        Assert.Contains(1, documents[1].RenderedPages);
        Assert.Contains(2, documents[1].RenderedPages);

        Task<bool> RenderSpread()
        {
            var layout = settings.Calculate(reader.VisiblePages.Select(slot => slot.PageSize).ToArray());
            var widths = reader.VisiblePages.Select((slot, i) => (slot, layout[i].PixelWidth))
                .ToDictionary(pair => pair.slot, pair => pair.PixelWidth);
            return reader.RenderVisibleAsync(widths, reader.BeginRenderPass(), settings);
        }
    });

    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    internal static Task RunOnDispatcherAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); completion.TrySetResult(); }
                catch (Exception exception) { completion.TrySetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class SnapshotOnlyDocument : IPagedDocument
    {
        public string FilePath => "test";
        public DocumentSnapshot Snapshot { get; } = new("test", 0, DateTime.UnixEpoch,
            Enumerable.Range(0, 5).Select(i => new PageMetadata(i, new PageSize(600, 900))).ToArray());
        public PageSize GetPageSize(int index) =>
            throw new InvalidOperationException("The UI must use the snapshot, not blocking metadata I/O.");
        public ConcurrentQueue<int> RenderedPages { get; } = new();
        public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken token)
        {
            RenderedPages.Enqueue(request.PageIndex);
            return Task.FromResult(new RenderedPage(4, 6, 16, new byte[96]));
        }
        public void Dispose() { }
    }

    private sealed class DelayedDocument : IPagedDocument
    {
        public string FilePath => "slow";
        public DocumentSnapshot Snapshot { get; } = new("slow", 0, DateTime.UnixEpoch,
            Enumerable.Range(0, 5).Select(i => new PageMetadata(i, new PageSize(600, 900))).ToArray());
        public bool SupportsRenderCancellation => true;
        public bool SupportsConcurrentRendering => true;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Cancelled;
        private int _started;
        public async Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken token)
        {
            if (request.PageIndex is 1 or 2)
            {
                // Both visible pages must be started concurrently despite neither finishing.
                if (Interlocked.Increment(ref _started) == 2) Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            }
            return new RenderedPage(4, 6, 16, new byte[96]);
        }
        public void Dispose() { }
    }

    private sealed class ResolvingDocument(bool failFirst = false) : IPagedDocument
    {
        private int _renders;
        public string FilePath => "resolving";
        public DocumentSnapshot Snapshot { get; } = new("resolving", 0, DateTime.UnixEpoch,
            new PageMetadata[] { new(0, new PageSize(1000, 1400)) });
        public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref _renders) == 1 && failFirst)
                throw new InvalidDataException("Simulated image failure");
            ((PageMetadata[])Snapshot.Pages)[0] = new PageMetadata(0, new PageSize(1200, 800));
            return Task.FromResult(new RenderedPage(6, 4, 24, new byte[96]));
        }
        public void Dispose() { }
    }
}
