using System.Collections.ObjectModel;
using ComicAgain.Domain;
using ComicAgain.Rendering;
using ComicAgain.Rendering.Pdfium;

namespace ComicAgain.ViewModels;

public sealed class ReaderViewModel : ObservableObject, IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PageRenderService? _renderer;
    private IPagedDocument? _document;
    private CancellationTokenSource _renderCancellation = new();
    private CancellationTokenSource? _metadataWarmupCancellation;
    private Task _metadataWarmupTask = Task.CompletedTask;
    private ReaderMode _readerMode = ReaderMode.DoublePage;
    private FitMode _fitMode = FitMode.FitPage;
    private bool _rightToLeft = true;
    private bool _keepCoverSingle = true;
    private int _currentPage;
    private int _pageCount;
    private double _zoom = 1;
    private string _title = "ComicAgain";
    private string _statusText = "打开一本 PDF 开始阅读";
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

    public async Task OpenAsync(string filePath)
    {
        await _loadGate.WaitAsync();
        try
        {
            IsBusy = true;
            StatusText = "正在打开 PDF…";
            var nextDocument = await Task.Run(() => PdfiumDocument.Open(filePath));
            var nextRenderer = new PageRenderService(nextDocument);

            CancelPendingRenders();
            await StopMetadataWarmupAsync();
            if (_renderer is not null)
            {
                await _renderer.DisposeAsync();
            }
            _document = nextDocument;
            _renderer = nextRenderer;
            PageCount = nextDocument.PageCount;
            CurrentPage = 0;
            Title = $"{Path.GetFileNameWithoutExtension(filePath)} — ComicAgain";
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

    public async Task RenderVisibleAsync(
        IReadOnlyDictionary<PageSlotViewModel, int> pixelWidths,
        CancellationToken cancellationToken)
    {
        if (_renderer is null || pixelWidths.Count == 0)
        {
            return;
        }

        var localRenderer = _renderer;
        var started = DateTime.UtcNow;
        var tasks = pixelWidths.Select(async pair =>
        {
            var request = RenderRequest.FullPage(
                pair.Key.PageIndex,
                pair.Value,
                RenderPriority.Immediate);
            var outcome = await localRenderer.GetAsync(request, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (VisiblePages.Contains(pair.Key))
            {
                pair.Key.Image = WpfBitmapAdapter.ToBitmapSource(outcome.Page);
            }

            return outcome;
        });

        var outcomes = await Task.WhenAll(tasks);
        var elapsed = DateTime.UtcNow - started;
        var cacheCount = outcomes.Count(result => result.CacheHit);
        var statistics = localRenderer.CacheStatistics;
        var cacheMegabytes = statistics.UsedBytes / 1024d / 1024d;
        StatusText = $"{outcomes.Length} 页 · {elapsed.TotalMilliseconds:F0} ms · 缓存 {cacheMegabytes:F0} MB" +
                     (cacheCount > 0 ? $" · 命中 {cacheCount}" : string.Empty) +
                     (statistics.Hits + statistics.Misses > 0 ? $" · {statistics.HitRate:P0}" : string.Empty);
    }

    public CancellationToken BeginRenderPass()
    {
        CancelPendingRenders();
        return _renderCancellation.Token;
    }

    public void Dispose()
    {
        CancelPendingRenders();
        StopMetadataWarmupAsync().GetAwaiter().GetResult();
        _renderCancellation.Dispose();
        _renderer?.Dispose();
        _loadGate.Dispose();
    }

    private void RebuildSpread()
    {
        CancelPendingRenders();
        VisiblePages.Clear();
        if (_document is null)
        {
            return;
        }

        var spread = SpreadPlanner.Create(CurrentPage, PageCount, ReaderMode, RightToLeft, KeepCoverSingle);
        CurrentPage = spread.AnchorPage;
        foreach (var pageIndex in spread.VisualPages)
        {
            VisiblePages.Add(new PageSlotViewModel(pageIndex, _document.GetPageSize(pageIndex)));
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

    private void CancelPendingRenders()
    {
        _renderCancellation.Cancel();
        _renderCancellation.Dispose();
        _renderCancellation = new CancellationTokenSource();
    }
}
