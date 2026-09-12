using System.Collections.ObjectModel;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;

namespace PAPERLEAP.ViewModels;

public sealed class ReaderViewModel : ObservableObject, IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PageRenderService? _renderer;
    private PageRenderService? _prefetchRenderer;
    private IPagedDocument? _document;
    private CancellationTokenSource _renderCancellation = new();
    private CancellationTokenSource? _prefetchCancellation;
    private HashSet<int>? _prefetchPages;
    private CancellationTokenSource? _metadataWarmupCancellation;
    private Task _metadataWarmupTask = Task.CompletedTask;
    private ReaderMode _readerMode = ReaderMode.DoublePage;
    private FitMode _fitMode = FitMode.FitPage;
    private bool _rightToLeft = true;
    private bool _keepCoverSingle = true;
    private int _currentPage;
    private int _pageCount;
    private double _zoom = 1;
    private string _title = "PAPERLEAP";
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

    public string PageLabel => PageCount == 0 ? "— / —" : $"{CurrentPage + 1} / {PageCount}";

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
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
            var nextRenderer = new PageRenderService(nextDocument,
                workerCount: nextDocument.SupportsConcurrentRendering ? 2 : 1);
            PageRenderService? nextPrefetchRenderer = null;
            try
            {
                // A second document handle keeps speculative decoding from blocking the reader.
                var prefetchDocument = await Task.Run(documentFactory);
                nextPrefetchRenderer = new PageRenderService(
                    prefetchDocument,
                    cacheBudgetBytes: 96L * 1024 * 1024);
            }
            catch
            {
                // Prefetch is an optimization; foreground reading must still work if a
                // second handle cannot be opened (locked/network files, memory pressure).
            }

            CancelPendingRenders();
            await StopMetadataWarmupAsync();
            if (_prefetchRenderer is not null)
            {
                await _prefetchRenderer.DisposeAsync();
            }
            if (_renderer is not null)
            {
                await _renderer.DisposeAsync();
            }
            _document = nextDocument;
            _renderer = nextRenderer;
            _prefetchRenderer = nextPrefetchRenderer;
            PageCount = nextDocument.PageCount;
            CurrentPage = 0;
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

        CurrentPage = SpreadPlanner.Create(
            zeroBasedPage,
            PageCount,
            ReaderMode,
            RightToLeft,
            KeepCoverSingle).AnchorPage;
        RebuildSpread();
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
        var started = DateTime.UtcNow;
        var tasks = pixelWidths.Select(async pair =>
        {
            pair.Key.LoadError = null;
            var request = RenderRequest.FullPage(
                pair.Key.PageIndex,
                pair.Value,
                RenderPriority.Immediate);
            try
            {
                var outcome = await localRenderer.GetAsync(request, cancellationToken);
                var image = await WpfBitmapAdapter.ToBitmapSourceAsync(outcome.Page, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (VisiblePages.Contains(pair.Key)) pair.Key.Image = image;
                return outcome;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (VisiblePages.Contains(pair.Key)) pair.Key.LoadError = exception.Message;
                throw;
            }
        });

        RenderOutcome[] outcomes;
        try { outcomes = await Task.WhenAll(tasks); }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var geometryChanged = false;
        foreach (var outcome in outcomes)
        {
            var slot = pixelWidths.Keys.First(page => page.PageIndex == outcome.Request.PageIndex);
            // Rendering has resolved metadata on the backend. Keep natural dimensions
            // (not scaled bitmap pixels), otherwise ActualSize can grow on every pass.
            var actual = localRenderer.Snapshot.Pages[outcome.Request.PageIndex].Size;
            if (Math.Abs(slot.PageSize.AspectRatio - actual.AspectRatio) > 0.005)
            {
                slot.PageSize = actual;
                geometryChanged = true;
            }
        }
        var elapsed = DateTime.UtcNow - started;
        var cacheCount = outcomes.Count(result => result.CacheHit);
        var statistics = localRenderer.CacheStatistics;
        var cacheMegabytes = statistics.UsedBytes / 1024d / 1024d;
        StatusText = $"{outcomes.Length} 页 · {elapsed.TotalMilliseconds:F0} ms · 缓存 {cacheMegabytes:F0} MB" +
                     (cacheCount > 0 ? $" · 命中 {cacheCount}" : string.Empty) +
                     (statistics.Hits + statistics.Misses > 0 ? $" · {statistics.HitRate:P0}" : string.Empty);
        if (layoutSettings is not null && !geometryChanged)
            StartAdjacentPrefetch(localRenderer, outcomes, layoutSettings);
        return geometryChanged;
    }

    public CancellationToken BeginRenderPass()
    {
        CancelPendingRenders(preserveVisiblePrefetch: true);
        return _renderCancellation.Token;
    }

    public void Dispose()
    {
        CancelPendingRenders();
        StopMetadataWarmupAsync().GetAwaiter().GetResult();
        _renderCancellation.Dispose();
        _prefetchRenderer?.Dispose();
        _renderer?.Dispose();
        _loadGate.Dispose();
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
            // Snapshot entries are replaced by background metadata/render work. Reading
            // one never waits for a document lock, disk access or archive decompression.
            VisiblePages.Add(new PageSlotViewModel(pageIndex, _document.Snapshot.Pages[pageIndex].Size));
        }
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
        // Give the initial layout and cover render an uncontested head start.
        await Task.Delay(250, cancellationToken).ConfigureAwait(false);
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

    private void StartAdjacentPrefetch(PageRenderService renderer, RenderOutcome[] visibleOutcomes,
        PageLayoutSettings layoutSettings)
    {
        CancelPrefetch();
        if (_document is null || _prefetchRenderer is null ||
            visibleOutcomes.Length == 0 || PageCount <= 1)
        {
            return;
        }

        var document = _document;
        var prefetchRenderer = _prefetchRenderer;
        var pages = new HashSet<int>();

        // Previous pages have already been viewed and therefore live in the foreground
        // cache. Only predict the next spread so idle work stays bounded.
        AddSpreadPages(SpreadPlanner.NextAnchor(
            CurrentPage, PageCount, ReaderMode, KeepCoverSingle));
        foreach (var visible in visibleOutcomes)
        {
            pages.Remove(visible.Request.PageIndex);
        }

        if (pages.Count == 0)
        {
            return;
        }

        _prefetchCancellation = new CancellationTokenSource();
        _prefetchPages = pages;
        _ = PrefetchPagesAsync(
            renderer,
            prefetchRenderer,
            document,
            pages,
            layoutSettings,
            _prefetchCancellation.Token);
        return;

        void AddSpreadPages(int anchor)
        {
            var spread = SpreadPlanner.Create(
                anchor, PageCount, ReaderMode, RightToLeft, KeepCoverSingle);
            foreach (var pageIndex in spread.VisualPages)
            {
                pages.Add(pageIndex);
            }
        }
    }

    private static async Task PrefetchPagesAsync(
        PageRenderService foregroundRenderer,
        PageRenderService prefetchRenderer,
        IPagedDocument document,
        IEnumerable<int> pages,
        PageLayoutSettings layoutSettings,
        CancellationToken cancellationToken)
    {
        try
        {
            // Metadata and bitmap preparation stay off the UI thread even on a cache hit.
            await Task.Run(async () =>
            {
                var indices = pages.ToArray();
                var sizes = indices.Select(index => document.Snapshot.Pages[index].Size).ToArray();
                var layout = layoutSettings.Calculate(sizes);
                for (var i = 0; i < indices.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var outcome = await prefetchRenderer.GetAsync(
                        RenderRequest.FullPage(indices[i], layout[i].PixelWidth, RenderPriority.Prefetch),
                        cancellationToken).ConfigureAwait(false);
                    _ = WpfBitmapAdapter.ToBitmapSource(outcome.Page);
                    foregroundRenderer.SeedCache(outcome.Request, outcome.Page);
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
        // A next-spread download that has just become visible is still useful.
        // Keep it so the shared disk cache can hand it to the foreground without
        // throwing away a partial HTTP response and downloading it again.
        if (!preserveVisiblePrefetch || _prefetchPages is null ||
            !_prefetchPages.Overlaps(SpreadPlanner.Create(
                CurrentPage, PageCount, ReaderMode, RightToLeft, KeepCoverSingle).VisualPages))
            CancelPrefetch();
        _renderCancellation.Cancel();
        _renderCancellation.Dispose();
        _renderCancellation = new CancellationTokenSource();
    }
}
