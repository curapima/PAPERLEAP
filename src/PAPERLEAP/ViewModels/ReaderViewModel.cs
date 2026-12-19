using System.Collections.ObjectModel;
using System.Diagnostics;
using PAPERLEAP.Domain;
using PAPERLEAP.Online;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;

namespace PAPERLEAP.ViewModels;

public enum ImageEnhancement { Original, Monochrome, AiDenoise, ComicHd }

public sealed class ReaderViewModel : ObservableObject, IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PageRenderService? _renderer;
    private PageRenderService? _prefetchRenderer;
    private Task<PageRenderService?>? _prefetchRendererTask;
    private IPagedDocument? _document;
    private OnlineReadingPrefetch? _onlinePrefetch;
    private CancellationTokenSource _renderCancellation = new();
    private CancellationTokenSource? _prefetchCancellation;
    private HashSet<int>? _prefetchPages;
    private CancellationTokenSource? _metadataWarmupCancellation;
    private Task _metadataWarmupTask = Task.CompletedTask;
    private ReaderMode _readerMode = ReaderMode.DoublePage;
    private FitMode _fitMode = FitMode.FitPage;
    private ReaderTheme _theme = ReaderTheme.Light;
    private bool _rightToLeft = true;
    private bool _keepCoverSingle = true;
    private ImageEnhancement _enhancement;
    private int _currentPage;
    private int _pageCount;
    private double _zoom = 1;
    private string _title = "PAPERLEAP";
    private string _displayTitle = "PAPERLEAP";
    private string _statusText = "打开一本漫画开始阅读";
    private bool _isBusy;

    public ObservableCollection<PageSlotViewModel> VisiblePages { get; } = new();

    public ReaderMode ReaderMode
    {
        get => _readerMode;
        set
        {
            if (SetProperty(ref _readerMode, value))
            {
                CurrentPage = SpreadPlanner.Create(CurrentPage, PageCount, value, RightToLeft, KeepCoverSingle).AnchorPage;
                RebuildSpread();
            }
        }
    }

    public FitMode FitMode
    {
        get => _fitMode;
        set => SetProperty(ref _fitMode, value);
    }

    public bool EnhanceMonochrome
    {
        get => Enhancement == ImageEnhancement.Monochrome;
        set => Enhancement = value ? ImageEnhancement.Monochrome : ImageEnhancement.Original;
    }

    public ImageEnhancement Enhancement
    {
        get => _enhancement;
        set
        {
            if (SetProperty(ref _enhancement, value))
            {
                RaisePropertyChanged(nameof(EnhanceMonochrome));
            }
        }
    }

    public ReaderTheme Theme
    {
        get => _theme;
        set
        {
            if (SetProperty(ref _theme, value))
            {
                RaisePropertyChanged(nameof(ThemeLabel));
            }
        }
    }

    public string ThemeLabel => Theme switch
    {
        ReaderTheme.Sepia => "暖纸",
        ReaderTheme.Dark => "暗夜",
        _ => "纸白"
    };

    public bool RightToLeft
    {
        get => _rightToLeft;
        set
        {
            if (SetProperty(ref _rightToLeft, value))
            {
                RebuildSpread();
            }
        }
    }

    public bool KeepCoverSingle
    {
        get => _keepCoverSingle;
        set
        {
            if (SetProperty(ref _keepCoverSingle, value))
            {
                RebuildSpread();
            }
        }
    }

    public int CurrentPage
    {
        get => _currentPage;
        set
        {
            var clamped = PageCount == 0 ? 0 : Math.Clamp(value, 0, PageCount - 1);
            if (SetProperty(ref _currentPage, clamped))
            {
                RaisePropertyChanged(nameof(PageLabel));
            }
        }
    }

    public int PageCount
    {
        get => _pageCount;
        private set
        {
            if (SetProperty(ref _pageCount, value))
            {
                RaisePropertyChanged(nameof(PageLabel));
            }
        }
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (SetProperty(ref _zoom, Math.Clamp(value, 0.25, 4)))
            {
                RaisePropertyChanged(nameof(ZoomLabel));
            }
        }
    }

    public string ZoomLabel => $"{Zoom:P0}";

    public string PageLabel
    {
        get
        {
            if (PageCount == 0) return "— / —";
            if (VisiblePages.Count >= 2)
            {
                var first = Math.Min(VisiblePages[0].PageIndex, VisiblePages[1].PageIndex) + 1;
                var second = Math.Max(VisiblePages[0].PageIndex, VisiblePages[1].PageIndex) + 1;
                return $"{first}–{second} / {PageCount}";
            }

            if (VisiblePages.Count == 1)
            {
                return $"{VisiblePages[0].PageIndex + 1} / {PageCount}";
            }

            return $"{CurrentPage + 1} / {PageCount}";
        }
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string DisplayTitle
    {
        get => _displayTitle;
        private set => SetProperty(ref _displayTitle, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool HasDocument => _document is not null;
    internal bool ReadingBackward { get; private set; }

    public void ReportStatus(string message) => StatusText = message;

    public async Task OpenAsync(string filePath)
    {
        await OpenAsync(
            () => ComicDocumentFactory.Open(filePath),
            ComicDocumentFactory.GetDisplayName(filePath));
    }

    public async Task OpenAsync(Func<IPagedDocument> documentFactory, string displayName)
    {
        ArgumentNullException.ThrowIfNull(documentFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        await _loadGate.WaitAsync();
        try
        {
            IsBusy = true;
            StatusText = "正在打开漫画…";
            var nextDocument = await Task.Run(documentFactory);
            var workerCount = nextDocument.SupportsConcurrentRendering
                ? Math.Clamp(Environment.ProcessorCount / 2, 2, 10)
                : 1;
            var nextRenderer = new PageRenderService(nextDocument, workerCount: workerCount, aiProcessor: ComicPageProcessor.Apply);

            // Only open an isolated prefetch handle for single-threaded backends that actually
            // benefit from a second handle, and do it lazily in the background so book opening
            // never waits for a second parse/open pass.
            Task<PageRenderService?>? nextPrefetchRendererTask = null;
            if (nextDocument.SupportsIsolatedPrefetchHandle)
            {
                nextPrefetchRendererTask = Task.Run<PageRenderService?>(() =>
                {
                    try
                    {
                        var prefetchDocument = documentFactory();
                        return new PageRenderService(
                            prefetchDocument,
                            cacheBudgetBytes: 96L * 1024 * 1024, aiProcessor: ComicPageProcessor.Apply);
                    }
                    catch
                    {
                        return null;
                    }
                });
            }

            CancelPendingRenders();
            await StopMetadataWarmupAsync();
            await DisposePrefetchRendererAsync();
            if (_renderer is not null)
            {
                await _renderer.DisposeAsync();
            }

            _document = nextDocument;
            _renderer = nextRenderer;
            _onlinePrefetch = nextDocument is OnlineComicDocument online
                ? new OnlineReadingPrefetch(online, nextRenderer) : null;
            ReadingBackward = false;
            _prefetchRenderer = null;
            _prefetchRendererTask = nextPrefetchRendererTask;
            PageCount = nextDocument.PageCount;
            CurrentPage = 0;
            DisplayTitle = displayName;
            Title = $"{displayName} — PAPERLEAP";
            RebuildSpread();
            StartMetadataWarmup(nextDocument);
            RaisePropertyChanged(nameof(HasDocument));
            StatusText = $"已载入 {PageCount} 页";
        }
        catch
        {
            StatusText = "打开失败";
            throw;
        }
        finally
        {
            IsBusy = false;
            _loadGate.Release();
        }
    }

    public void GoNext()
    {
        if (!HasDocument)
        {
            return;
        }

        var next = SpreadPlanner.NextAnchor(CurrentPage, PageCount, ReaderMode, KeepCoverSingle);
        if (next != CurrentPage)
        {
            ReadingBackward = false;
            CurrentPage = next;
            RebuildSpread();
        }
    }

    public void GoPrevious()
    {
        if (!HasDocument)
        {
            return;
        }

        var previous = SpreadPlanner.PreviousAnchor(CurrentPage, ReaderMode, KeepCoverSingle);
        if (previous != CurrentPage)
        {
            ReadingBackward = true;
            CurrentPage = previous;
            RebuildSpread();
        }
    }

    public void GoToPage(int zeroBasedPage)
    {
        if (!HasDocument)
        {
            return;
        }

        ReadingBackward = zeroBasedPage == int.MaxValue || zeroBasedPage < CurrentPage;
        CurrentPage = SpreadPlanner.Create(
            zeroBasedPage,
            PageCount,
            ReaderMode,
            RightToLeft,
            KeepCoverSingle).AnchorPage;
        RebuildSpread();
    }

    private RenderRequest VisibleRequest(PageSlotViewModel slot, int width, PageLayoutSettings? layout)
    {
        // A fresh slot may not have been measured when navigation checks the prefetch cache.
        var height = slot.DisplayHeight;
        if (height <= 0 && layout is not null)
            height = layout.GetDisplayHeight(VisiblePages.Select(page => page.PageSize).ToArray());
        return RenderRequest.ForReader(slot.PageIndex, width, height, layout, RenderPriority.Immediate);
    }

    /// <summary>
    /// Synchronously binds already-cached bitmaps directly onto the visible slots before slide
    /// animation begins. Returns true when every visible slot hit synchronously with settled geometry.
    /// </summary>
    public bool TryApplyCachedVisible(
        IReadOnlyDictionary<PageSlotViewModel, int> pixelWidths,
        PageLayoutSettings? layoutSettings = null)
    {
        if (_renderer is null || pixelWidths.Count == 0)
        {
            return false;
        }

        var localRenderer = _renderer;
        var outcomes = new RenderOutcome[pixelWidths.Count];
        var index = 0;
        var allHit = true;
        var geometryChanged = false;

        foreach (var pair in pixelWidths)
        {
            var request = VisibleRequest(pair.Key, pair.Value, layoutSettings);

            if (localRenderer.TryGetCached(request, out var outcome, recordMiss: false)
                && outcome is not null
                && WpfBitmapAdapter.TryGetCached(outcome.Page, out var bitmap)
                && bitmap is not null)
            {
                pair.Key.LoadError = null;
                pair.Key.Image = bitmap;
                var actual = localRenderer.Snapshot.Pages[outcome.Request.PageIndex].Size;
                if (Math.Abs(pair.Key.PageSize.AspectRatio - actual.AspectRatio) > 0.005)
                {
                    pair.Key.PageSize = actual;
                    geometryChanged = true;
                }

                outcomes[index++] = outcome;
            }
            else
            {
                allHit = false;
            }
        }

        if (!allHit || geometryChanged)
        {
            return false;
        }

        UpdateRenderStatus(localRenderer, outcomes, TimeSpan.Zero);
        if (layoutSettings is not null)
        {
            StartAdjacentPrefetch(localRenderer, outcomes, layoutSettings);
        }

        return true;
    }

    public async Task<bool> RenderVisibleAsync(
        IReadOnlyDictionary<PageSlotViewModel, int> pixelWidths,
        CancellationToken cancellationToken,
        PageLayoutSettings? layoutSettings = null)
    {
        if (_renderer is null || pixelWidths.Count == 0)
        {
            return false;
        }

        var localRenderer = _renderer;
        var stopwatch = Stopwatch.StartNew();
        var outcomes = new RenderOutcome[pixelWidths.Count];
        List<(int Index, Task<RenderOutcome> Task)>? pending = null;
        var slotIndex = 0;

        foreach (var pair in pixelWidths)
        {
            var currentIndex = slotIndex++;
            pair.Key.LoadError = null;
            var request = VisibleRequest(pair.Key, pair.Value, layoutSettings);

            // Fast synchronous hit path avoids Task / state-machine allocation completely.
            if (localRenderer.TryGetCached(request, out var cachedOutcome, recordMiss: false)
                && cachedOutcome is not null
                && WpfBitmapAdapter.TryGetCached(cachedOutcome.Page, out var cachedBitmap)
                && cachedBitmap is not null)
            {
                if (VisiblePages.Contains(pair.Key))
                {
                    pair.Key.Image = cachedBitmap;
                }

                outcomes[currentIndex] = cachedOutcome;
                continue;
            }

            pending ??= new List<(int, Task<RenderOutcome>)>(pixelWidths.Count);
            pending.Add((currentIndex, RenderSlotAsync(localRenderer, pair.Key, request, cancellationToken)));
        }

        // Start the next downloads as soon as visible work has priority, even during
        // the preview pass or while the current page still has placeholder dimensions.
        if (layoutSettings is not null && !cancellationToken.IsCancellationRequested)
        {
            _onlinePrefetch?.Update(CurrentPage, ReaderMode, KeepCoverSingle, ReadingBackward, layoutSettings);
        }

        if (pending is not null)
        {
            try
            {
                var results = await Task.WhenAll(pending.Select(item => item.Task));
                for (var i = 0; i < pending.Count; i++)
                {
                    outcomes[pending[i].Index] = results[i];
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var geometryChanged = false;
        foreach (var outcome in outcomes)
        {
            var slot = pixelWidths.Keys.First(page => page.PageIndex == outcome.Request.PageIndex);
            var actual = localRenderer.Snapshot.Pages[outcome.Request.PageIndex].Size;
            if (Math.Abs(slot.PageSize.AspectRatio - actual.AspectRatio) > 0.005)
            {
                slot.PageSize = actual;
                geometryChanged = true;
            }
        }

        stopwatch.Stop();
        UpdateRenderStatus(localRenderer, outcomes, stopwatch.Elapsed);
        if (layoutSettings is not null && !geometryChanged && _onlinePrefetch is null)
        {
            StartAdjacentPrefetch(localRenderer, outcomes, layoutSettings);
        }

        return geometryChanged;
    }

    private async Task<RenderOutcome> RenderSlotAsync(
        PageRenderService localRenderer,
        PageSlotViewModel slot,
        RenderRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await localRenderer.GetAsync(request, cancellationToken);
            var image = await WpfBitmapAdapter.ToBitmapSourceAsync(outcome.Page, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (VisiblePages.Contains(slot))
            {
                slot.Image = image;
            }

            return outcome;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (VisiblePages.Contains(slot))
            {
                slot.LoadError = exception.Message;
            }

            throw;
        }
    }

    private void UpdateRenderStatus(
        PageRenderService localRenderer,
        RenderOutcome[] outcomes,
        TimeSpan elapsed)
    {
        var cacheCount = outcomes.Count(result => result.CacheHit);
        var statistics = localRenderer.CacheStatistics;
        var cacheMegabytes = statistics.UsedBytes / 1024d / 1024d;
        StatusText = $"{outcomes.Length} 页 · {elapsed.TotalMilliseconds:F0} ms · 缓存 {cacheMegabytes:F0} MB" +
                     (cacheCount > 0 ? $" · 命中 {cacheCount}" : string.Empty) +
                     (statistics.Hits + statistics.Misses > 0 ? $" · {statistics.HitRate:P0}" : string.Empty);
    }

    public CancellationToken BeginRenderPass()
    {
        CancelPendingRenders(preserveVisiblePrefetch: true);
        return _renderCancellation.Token;
    }

    internal void SuspendOnlineReading()
    {
        if (_onlinePrefetch is not null) CancelPendingRenders();
    }

    public void Dispose()
    {
        CancelPendingRenders();
        StopMetadataWarmupAsync().GetAwaiter().GetResult();
        _renderCancellation.Dispose();
        DisposePrefetchRendererAsync().GetAwaiter().GetResult();
        _renderer?.Dispose();
        _loadGate.Dispose();
    }

    private async Task DisposePrefetchRendererAsync()
    {
        var task = _prefetchRendererTask;
        _prefetchRendererTask = null;
        if (task is not null)
        {
            try
            {
                var created = await task.ConfigureAwait(false);
                if (created is not null && !ReferenceEquals(created, _prefetchRenderer))
                {
                    await created.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        if (_prefetchRenderer is not null)
        {
            await _prefetchRenderer.DisposeAsync().ConfigureAwait(false);
            _prefetchRenderer = null;
        }
    }

    private void RebuildSpread()
    {
        CancelPendingRenders(preserveVisiblePrefetch: true);
        VisiblePages.Clear();
        if (_document is null)
        {
            return;
        }

        var spread = SpreadPlanner.Create(CurrentPage, PageCount, ReaderMode, RightToLeft, KeepCoverSingle);
        CurrentPage = spread.AnchorPage;
        foreach (var pageIndex in spread.VisualPages)
        {
            VisiblePages.Add(new PageSlotViewModel(pageIndex, _document.Snapshot.Pages[pageIndex].Size));
        }
        RaisePropertyChanged(nameof(PageLabel));
    }

    private void StartMetadataWarmup(IPagedDocument document)
    {
        _metadataWarmupCancellation = new CancellationTokenSource();
        var cancellationToken = _metadataWarmupCancellation.Token;
        _metadataWarmupTask = WarmMetadataAfterFirstPaintAsync(document, cancellationToken);
    }

    private static async Task WarmMetadataAfterFirstPaintAsync(
        IPagedDocument document,
        CancellationToken cancellationToken)
    {
        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        await document.WarmPageMetadataAsync(1, cancellationToken).ConfigureAwait(false);
    }

    private async Task StopMetadataWarmupAsync()
    {
        var cancellation = _metadataWarmupCancellation;
        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            await _metadataWarmupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
            _metadataWarmupCancellation = null;
            _metadataWarmupTask = Task.CompletedTask;
        }
    }

    private void StartAdjacentPrefetch(
        PageRenderService renderer,
        RenderOutcome[] visibleOutcomes,
        PageLayoutSettings layoutSettings)
    {
        if (_onlinePrefetch is not null)
        {
            _onlinePrefetch.Update(CurrentPage, ReaderMode, KeepCoverSingle, ReadingBackward, layoutSettings);
            return;
        }

        CancelPrefetch();
        if (_document is null || visibleOutcomes.Length == 0 || PageCount <= 1)
        {
            return;
        }

        var document = _document;
        var visibleSet = new HashSet<int>(visibleOutcomes.Select(v => v.Request.PageIndex));
        var spreadPlans = new List<(int[] Pages, RenderPriority Priority)>();
        var plannedPages = new HashSet<int>();

        void AddSpread(int anchor, RenderPriority priority)
        {
            var spread = SpreadPlanner.Create(anchor, PageCount, ReaderMode, RightToLeft, KeepCoverSingle);
            var unique = spread.VisualPages
                .Where(page => !visibleSet.Contains(page) && plannedPages.Add(page))
                .ToArray();
            if (unique.Length > 0)
            {
                spreadPlans.Add((spread.VisualPages.ToArray(), priority));
            }
        }

        // Local backends (images, CBZ, 7Z, PDF) prefetch up to 3 spreads ahead + 1 behind.
        var maxForwardSpreads = document.SupportsRenderCancellation ? 1 : 3;
        var anchor = CurrentPage;
        for (var step = 0; step < maxForwardSpreads; step++)
        {
            var nextAnchor = SpreadPlanner.NextAnchor(anchor, PageCount, ReaderMode, KeepCoverSingle);
            if (nextAnchor == anchor) break;
            AddSpread(nextAnchor, step == 0 ? RenderPriority.Prefetch : RenderPriority.Background);
            anchor = nextAnchor;
        }

        if (!document.SupportsRenderCancellation)
        {
            var previousAnchor = SpreadPlanner.PreviousAnchor(CurrentPage, ReaderMode, KeepCoverSingle);
            if (previousAnchor != CurrentPage)
            {
                AddSpread(previousAnchor, RenderPriority.Background);
            }
        }

        if (plannedPages.Count == 0)
        {
            return;
        }

        var prefetchRendererTask = _prefetchRenderer is not null
            ? Task.FromResult<PageRenderService?>(_prefetchRenderer)
            : _prefetchRendererTask;

        _prefetchCancellation = new CancellationTokenSource();
        _prefetchPages = plannedPages;
        _ = PrefetchSpreadsAsync(
            renderer,
            prefetchRendererTask,
            document,
            spreadPlans,
            visibleSet,
            layoutSettings,
            _prefetchCancellation.Token);
    }

    private async Task PrefetchSpreadsAsync(
        PageRenderService foregroundRenderer,
        Task<PageRenderService?>? isolatedPrefetchTask,
        IPagedDocument document,
        List<(int[] Pages, RenderPriority Priority)> spreadPlans,
        HashSet<int> visibleSet,
        PageLayoutSettings layoutSettings,
        CancellationToken cancellationToken)
    {
        try
        {
            PageRenderService? isolatedPrefetch = null;
            if (isolatedPrefetchTask is not null)
            {
                isolatedPrefetch = await isolatedPrefetchTask.ConfigureAwait(false);
                if (isolatedPrefetch is not null)
                {
                    _prefetchRenderer = isolatedPrefetch;
                }
            }

            var targetRenderer = isolatedPrefetch ?? foregroundRenderer;
            var seedForeground = isolatedPrefetch is not null;

            await Task.Run(async () =>
            {
                foreach (var (spreadPages, priority) in spreadPlans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sizes = new PageSize[spreadPages.Length];
                    for (var i = 0; i < spreadPages.Length; i++)
                    {
                        sizes[i] = document.Snapshot.Pages[spreadPages[i]].Size;
                    }

                    var layout = layoutSettings.Calculate(sizes);
                    var requests = new List<RenderRequest>(spreadPages.Length);
                    for (var i = 0; i < spreadPages.Length; i++)
                    {
                        if (visibleSet.Contains(spreadPages[i])) continue;
                        var req = RenderRequest.ForReader(spreadPages[i], layout[i].PixelWidth,
                            layout[i].Height, layoutSettings, priority);
                        if (!foregroundRenderer.IsCached(req))
                        {
                            requests.Add(req);
                        }
                    }

                    if (requests.Count == 0) continue;

                    if (document.SupportsConcurrentRendering && !seedForeground && requests.Count > 1)
                    {
                        var batchTasks = requests.Select(async req =>
                        {
                            var outcome = await targetRenderer.GetAsync(req, cancellationToken).ConfigureAwait(false);
                            _ = WpfBitmapAdapter.ToBitmapSource(outcome.Page);
                        });
                        await Task.WhenAll(batchTasks).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var req in requests)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var outcome = await targetRenderer.GetAsync(req, cancellationToken).ConfigureAwait(false);
                            _ = WpfBitmapAdapter.ToBitmapSource(outcome.Page);
                            if (seedForeground)
                            {
                                foregroundRenderer.SeedCache(outcome.Request, outcome.Page);
                            }
                        }
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
            // Prefetch is opportunistic and must never interrupt foreground reading.
        }
    }

    private void CancelPrefetch()
    {
        var cancellation = _prefetchCancellation;
        _prefetchCancellation = null;
        _prefetchPages = null;
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private void CancelPendingRenders(bool preserveVisiblePrefetch = false)
    {
        if (!preserveVisiblePrefetch) _onlinePrefetch?.Cancel();
        if (!preserveVisiblePrefetch || _prefetchPages is null ||
            !_prefetchPages.Overlaps(SpreadPlanner.Create(
                CurrentPage, PageCount, ReaderMode, RightToLeft, KeepCoverSingle).VisualPages))
        {
            CancelPrefetch();
        }

        _renderCancellation.Cancel();
        _renderCancellation.Dispose();
        _renderCancellation = new CancellationTokenSource();
    }
}
