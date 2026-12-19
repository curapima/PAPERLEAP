using System.Collections.Concurrent;
using System.Diagnostics;

namespace PAPERLEAP.Rendering;

public sealed class PageRenderService : IDisposable, IAsyncDisposable
{
    private const int WidthBucket = 128;
    private const int PriorityCount = 4;
    private readonly IPagedDocument _document;
    private readonly Func<RenderedPage, RenderRequest, CancellationToken, RenderedPage>? _aiProcessor;
    private readonly ByteBudgetLruCache<RenderKey, RenderedPage> _cache;
    private readonly ConcurrentDictionary<RenderKey, RenderOperation> _inFlight = new();
    private readonly ConcurrentQueue<RenderOperation>[] _queues;
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private int _disposed;

    public PageRenderService(
        IPagedDocument document,
        long? cacheBudgetBytes = null,
        int workerCount = 1,
        Func<RenderedPage, RenderRequest, CancellationToken, RenderedPage>? aiProcessor = null)
    {
        _aiProcessor = aiProcessor;
        _document = document ?? throw new ArgumentNullException(nameof(document));
        if (workerCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        }

        var budget = cacheBudgetBytes ?? CalculateDefaultCacheBudget();
        _cache = new ByteBudgetLruCache<RenderKey, RenderedPage>(budget, page => page.SizeBytes);
        _queues = Enumerable.Range(0, PriorityCount)
            .Select(_ => new ConcurrentQueue<RenderOperation>())
            .ToArray();
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(WorkerLoopAsync))
            .ToArray();
    }

    public DocumentSnapshot Snapshot => _document.Snapshot;

    public long CacheBytes => _cache.UsedBytes;

    public CacheStatistics CacheStatistics => _cache.Statistics;

    public int PendingCount => _inFlight.Count;

    public static long CalculateDefaultCacheBudget()
    {
        const long minimum = 512L * 1024 * 1024;
        const long maximum = 2L * 1024 * 1024 * 1024;
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (available <= 0)
        {
            return minimum;
        }

        return Math.Clamp(available / 6, minimum, maximum);
    }

    public bool TryGetCached(
        RenderRequest request,
        out RenderOutcome? outcome,
        bool recordMiss = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        var normalized = Normalize(request);
        var key = RenderKey.From(normalized);
        var retention = GetRetention(normalized.Priority);
        if (_cache.TryGet(key, out var cached, retention, recordMiss) && cached is not null)
        {
            outcome = new RenderOutcome(cached, true, TimeSpan.Zero, normalized);
            return true;
        }

        outcome = null;
        return false;
    }

    public bool IsCached(RenderRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(request);
        var normalized = Normalize(request);
        return _cache.ContainsKey(RenderKey.From(normalized));
    }

    public Task<RenderOutcome> GetAsync(
        RenderRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var normalized = Normalize(request);
        var key = RenderKey.From(normalized);
        var retention = GetRetention(normalized.Priority);
        if (_cache.TryGet(key, out var cached, retention) && cached is not null)
        {
            return Task.FromResult(new RenderOutcome(cached, true, TimeSpan.Zero, normalized));
        }

        return GetSlowAsync(request, normalized, key, cancellationToken);
    }

    private async Task<RenderOutcome> GetSlowAsync(
        RenderRequest request,
        RenderRequest normalized,
        RenderKey key,
        CancellationToken cancellationToken)
    {
        var candidate = new RenderOperation(key, normalized, normalized.UsesAi || _document.SupportsRenderCancellation);
        var operation = _inFlight.GetOrAdd(key, candidate);
        if (ReferenceEquals(operation, candidate))
        {
            Enqueue(operation, normalized.Priority);
        }
        else
        {
            candidate.Dispose();
            if (operation.Promote(normalized.Priority))
            {
                Enqueue(operation, normalized.Priority);
            }
        }

        operation.AddWaiter();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var page = await operation.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new RenderOutcome(page, false, stopwatch.Elapsed, normalized);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _inFlight.TryRemove(
                new KeyValuePair<RenderKey, RenderOperation>(operation.Key, operation));
            return await GetAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            operation.ReleaseWaiter();
        }
    }

    public void SeedCache(RenderRequest request, RenderedPage page)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(page);

        var normalized = Normalize(request);
        _cache.Set(RenderKey.From(normalized), page, GetRetention(normalized.Priority));
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var operation in _inFlight.Values)
        {
            operation.Cancel();
        }

        _shutdown.Cancel();
        _queueSignal.Release(_workers.Length);
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _cache.Clear();
        _document.Dispose();
        _queueSignal.Dispose();
        _shutdown.Dispose();
    }

    private static RenderRequest Normalize(RenderRequest request)
    {
        request.Region.Validate();
        if (request.IsDisplaySized)
        {
            // A second resample in WPF softens strokes even with the filters off.
            var width = Math.Clamp(request.TargetPixelWidth, 128, 12_288);
            return width == request.TargetPixelWidth ? request : request with { TargetPixelWidth = width };
        }

        const RenderFlags enhancements = RenderFlags.EnhanceMonochrome | RenderFlags.AiDenoise | RenderFlags.ComicHd;
        if ((request.Flags & enhancements) != 0 || request.TargetPixelHeight is not null)
        {
            request = request with { Flags = request.Flags & ~enhancements, TargetPixelHeight = null };
        }

        var bucketedWidth = Math.Clamp(
            (int)Math.Ceiling(request.TargetPixelWidth / (double)WidthBucket) * WidthBucket,
            128,
            request.Region.IsFull ? 12_288 : 262_144);
        return request.TargetPixelWidth == bucketedWidth
            ? request
            : request with { TargetPixelWidth = bucketedWidth };
    }

    private void Enqueue(RenderOperation operation, RenderPriority priority)
    {
        _queues[(int)priority].Enqueue(operation);
        _queueSignal.Release();
    }

    private async Task WorkerLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                await _queueSignal.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!TryDequeue(out var operation) || operation is null)
            {
                continue;
            }

            if (!operation.TryStart())
            {
                if (operation.IsCompleted)
                {
                    _inFlight.TryRemove(
                        new KeyValuePair<RenderKey, RenderOperation>(operation.Key, operation));
                    operation.Dispose();
                }

                continue;
            }

            try
            {
                // Only the processor can turn a native-size input into the display-size result.
                var request = operation.Request;
                var processor = request.UsesAi ? _aiProcessor : null;
                var input = processor is null ? request : request with { AllowNativeInput = true };
                var page = await _document.RenderAsync(input, operation.Token).ConfigureAwait(false);
                operation.Token.ThrowIfCancellationRequested();
                if (processor is not null)
                {
                    page = processor(page, request, operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                }
                _cache.Set(operation.Key, page, GetRetention(operation.Priority));
                operation.Complete(page);
            }
            catch (OperationCanceledException)
            {
                operation.CompleteCanceled();
            }
            catch (Exception exception)
            {
                operation.CompleteException(exception);
            }
            finally
            {
                _inFlight.TryRemove(
                    new KeyValuePair<RenderKey, RenderOperation>(operation.Key, operation));
                operation.Dispose();
            }
        }
    }

    private bool TryDequeue(out RenderOperation? operation)
    {
        for (var priority = PriorityCount - 1; priority >= 0; priority--)
        {
            while (_queues[priority].TryDequeue(out operation))
            {
                if (operation.IsCompleted)
                {
                    _inFlight.TryRemove(
                        new KeyValuePair<RenderKey, RenderOperation>(operation.Key, operation));
                    operation.Dispose();
                    continue;
                }
                if (!operation.IsCompleted && (int)operation.Priority >= priority)
                {
                    return true;
                }
            }
        }

        operation = null;
        return false;
    }

    private static CacheRetention GetRetention(RenderPriority priority) => priority switch
    {
        RenderPriority.Background => CacheRetention.Transient,
        RenderPriority.Prefetch => CacheRetention.Normal,
        _ => CacheRetention.Protected
    };

    private readonly record struct RenderKey(
        int PageIndex,
        int PixelWidth,
        int? PixelHeight,
        PageRegion Region,
        RenderFlags Flags,
        uint BackgroundColor)
    {
        public static RenderKey From(RenderRequest request) =>
            new(
                request.PageIndex,
                request.TargetPixelWidth,
                request.TargetPixelHeight,
                request.Region,
                request.Flags,
                request.BackgroundColor);
    }

    private sealed class RenderOperation : IDisposable
    {
        private readonly TaskCompletionSource<RenderedPage> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cancellation = new();
        private int _priority;
        private int _started;
        private int _waiters;
        private readonly bool _cancelWhenAbandoned;

        public RenderOperation(RenderKey key, RenderRequest request, bool cancelWhenAbandoned)
        {
            Key = key;
            Request = request;
            _priority = (int)request.Priority;
            _cancelWhenAbandoned = cancelWhenAbandoned;
            Token = _cancellation.Token;
        }

        public RenderKey Key { get; }
        public RenderRequest Request { get; private set; }
        public RenderPriority Priority => (RenderPriority)Volatile.Read(ref _priority);
        public Task<RenderedPage> Task => _completion.Task;
        public CancellationToken Token { get; }
        public bool IsCompleted => _completion.Task.IsCompleted;

        public void AddWaiter() => Interlocked.Increment(ref _waiters);

        public void ReleaseWaiter()
        {
            if (Interlocked.Decrement(ref _waiters) == 0 &&
                (_cancelWhenAbandoned || Volatile.Read(ref _started) == 0) &&
                !IsCompleted)
            {
                // Cancel obsolete downloads, but let non-interruptible native work
                // finish and enter the cache for a resize or quick page reversal.
                Cancel();
            }
        }

        public bool Promote(RenderPriority priority)
        {
            while (true)
            {
                var current = Volatile.Read(ref _priority);
                if ((int)priority <= current)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _priority, (int)priority, current) == current)
                {
                    Request = Request with { Priority = priority };
                    return Volatile.Read(ref _started) == 0;
                }
            }
        }

        public bool TryStart()
        {
            if (Token.IsCancellationRequested)
            {
                CompleteCanceled();
                return false;
            }

            return Interlocked.CompareExchange(ref _started, 1, 0) == 0;
        }

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (Volatile.Read(ref _started) == 0)
            {
                CompleteCanceled();
            }
        }

        public void Complete(RenderedPage page) => _completion.TrySetResult(page);

        public void CompleteCanceled() => _completion.TrySetCanceled(Token);

        public void CompleteException(Exception exception) => _completion.TrySetException(exception);

        public void Dispose() => _cancellation.Dispose();
    }
}

public sealed record RenderOutcome(
    RenderedPage Page,
    bool CacheHit,
    TimeSpan Duration,
    RenderRequest Request);
