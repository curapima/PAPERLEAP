using PAPERLEAP.Domain;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

// Mirrors reader.Session.window. The unit of navigation is a spread, but each
// image can download and decode independently in the spread's visual order.
internal sealed record ReadingWindow(PageSpread Current, ReaderMode Mode, bool RightToLeft,
    bool CoverSingle, bool Backward, int Width, int Height)
{
    public IReadOnlyList<(PageSpread Spread, bool Decode)> Neighbors(int count, bool metered,
        int ahead = 6, int decodeAhead = 3)
    {
        int Step(int page, bool previous) => previous
            ? SpreadPlanner.PreviousAnchor(page, Mode, CoverSingle)
            : SpreadPlanner.NextAnchor(page, count, Mode, CoverSingle);

        PageSpread Spread(int page) => SpreadPlanner.Create(page, count, Mode, RightToLeft, CoverSingle);
        var limit = metered ? Math.Min(2, ahead) : ahead;
        var decodeLimit = metered ? Math.Min(2, decodeAhead) : decodeAhead;
        var neighbors = new List<(PageSpread, bool)>(limit + 1);
        var anchor = Current.AnchorPage;
        for (int distance = 1; distance <= limit; distance++)
        {
            var next = Step(anchor, Backward);
            if (next == anchor) break;
            neighbors.Add((Spread(next), distance <= decodeLimit));
            anchor = next;
        }
        var behind = Step(Current.AnchorPage, !Backward);
        if (behind != Current.AnchorPage)
            neighbors.Insert(Math.Min(2, neighbors.Count), (Spread(behind), true));
        return neighbors;
    }
}

// The window, outgoing animation and current frame can all use the same immutable
// original. Each gets its own lease; replacing a UI image during enhancement
// must not dispose a bitmap still cached for the return trip.
internal sealed class PageImage<T> : IDisposable where T : class, IDisposable
{
    private sealed class Shared(T value)
    {
        public readonly T Value = value;
        public int References = 1;
    }

    private Shared? _shared;
    public T Value => (_shared ?? throw new ObjectDisposedException(nameof(PageImage<T>))).Value;

    public PageImage(T value) => _shared = new Shared(value);

    private PageImage(Shared shared)
    {
        Interlocked.Increment(ref shared.References);
        _shared = shared;
    }

    // Only the cache owner shares its lease, under the scheduler lock.
    public PageImage<T> Share() => new(_shared ?? throw new ObjectDisposedException(nameof(PageImage<T>)));

    public void Dispose()
    {
        var shared = Interlocked.Exchange(ref _shared, null);
        if (shared != null && Interlocked.Decrement(ref shared.References) == 0) shared.Value.Dispose();
    }
}

// One transfer per page across turns. Promotion only interrupts background
// queueing, never an in-flight HTTP request.
internal sealed class OnlineReader<T>(
    int count, bool metered,
    Func<int, OnlineImagePriority, CancellationToken, CancellationToken, Task<byte[]>> fetch,
    Func<int, byte[], int, int, CancellationToken, Task<T>> decode,
    Func<T, long> byteCount, long budget,
    int maxBackground = 3, int ahead = 6, int decodeAhead = 3, int recentCapacity = 8,
    Action? onPageReady = null) : IDisposable where T : class, IDisposable
{
    private enum Stage { Queued, Downloading, Encoded, Decoding, Ready, Failed }

    private sealed class Page(int index)
    {
        public readonly int Index = index;
        public readonly CancellationTokenSource Lifetime = new();
        public CancellationTokenSource? Promotion;
        public int Width, Height;
        public Stage Stage;
        public bool Visible, Decode, Foreground, Next;
        public bool HasPriority => Foreground || Promotion?.IsCancellationRequested == true;
        public byte[]? Data;
        public PageImage<T>? Image;
        public long Size;

        public bool CanReuse(int width, int height)
        {
            // A rotation changes decode dimensions, never the original bytes.
            return Stage is not (Stage.Decoding or Stage.Ready) || (Width == width && Height == height);
        }

        public void Plan(int width, int height, bool visible, bool prepare, bool next)
        {
            if (visible && Stage == Stage.Failed) Stage = Stage.Queued;
            // Revisit the shared encoded cache when promoted, but don't decode a
            // bitmap evicted for lack of space again on every unrelated turn.
            if (prepare && (visible || (next && !Next) || !Decode || Width != width || Height != height) &&
                Stage == Stage.Encoded && Data == null)
                Stage = Stage.Queued;
            Width = width;
            Height = height;
            Visible = visible;
            Decode = prepare;
            Next = next;
        }

        public void Release()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
            Image?.Dispose();
            Image = null;
            Data = null;
        }
    }

    private readonly object _gate = new();
    private readonly List<Page> _window = [];
    // Recently decoded pages outside the network window may use leftover bytes.
    // They never schedule work or increase the bitmap budget.
    private readonly List<Page> _recent = [];
    private readonly int _workers = Math.Clamp(Environment.ProcessorCount, 2, 4);
    private readonly int _maxBackground = Math.Max(1, maxBackground);
    private readonly int _ahead = Math.Max(1, ahead);
    private readonly int _decodeAhead = Math.Max(1, decodeAhead);
    private readonly int _recentCapacity = Math.Max(1, recentCapacity);
    private int _foreground, _background, _decoding, _speculative;
    private TaskCompletionSource<PageImage<T>[]>? _frame;
    private bool _closed;

    public bool TryPeek(PageSpread spread, int width, int height, out PageImage<T>[] images)
    {
        images = [];
        if (width <= 0 || height <= 0) return false;
        var visual = spread.VisualPages;
        var pageWidth = Math.Max(1, width / visual.Count);
        lock (_gate)
        {
            if (_closed) return false;
            Page? first = null, second = null;
            for (int i = 0; i < visual.Count; i++)
            {
                var found = FindReadyLocked(visual[i], pageWidth, height);
                if (found == null) return false;
                if (i == 0) first = found;
                else second = found;
            }
            images = visual.Count == 2
                ? [first!.Image!.Share(), second!.Image!.Share()]
                : [first!.Image!.Share()];
            return true;
        }
    }

    private Page? FindReadyLocked(int index, int width, int height)
    {
        for (int i = 0; i < _window.Count; i++)
        {
            var page = _window[i];
            if (page.Index == index && page.Image != null && page.Width == width && page.Height == height)
                return page;
        }
        for (int i = 0; i < _recent.Count; i++)
        {
            var page = _recent[i];
            if (page.Index == index && page.Image != null && page.Width == width && page.Height == height)
                return page;
        }
        return null;
    }

    public Task<PageImage<T>[]> NavigateAsync(ReadingWindow view)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _frame?.TrySetCanceled();
            var frame = _frame = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var previous = new Dictionary<int, Page>(_window.Count + _recent.Count);
            for (int i = 0; i < _window.Count; i++) previous[_window[i].Index] = _window[i];
            for (int i = 0; i < _recent.Count; i++) previous.TryAdd(_recent[i].Index, _recent[i]);
            _window.Clear();
            _recent.Clear();
            int spareTransfers = 2;
            Add(view.Current, true, true, false);
            bool next = true;
            foreach (var (spread, prepare) in view.Neighbors(count, metered, _ahead, _decodeAhead))
            {
                Add(spread, false, prepare, next);
                next = false;
            }
            // Cancellation can synchronously resume a worker. Publish the complete
            // replacement window before releasing any old entries, even on rotation.
            foreach (var page in previous.Values)
            {
                if (page.Image != null && page.Height == view.Height && _recent.Count < _recentCapacity &&
                    !ContainsWindowLocked(page.Index))
                    _recent.Add(page);
                else page.Release();
            }
            for (int i = 0; i < _window.Count; i++)
                if (_window[i].Visible) _window[i].Promotion?.Cancel();
            Schedule();
            return frame.Task;

            void Add(PageSpread spread, bool visible, bool prepare, bool next)
            {
                var width = Math.Max(1, view.Width / spread.VisualPages.Count);
                foreach (int index in spread.VisualPages)
                {
                    // A slow previous image can finish if its slot isn't needed for
                    // the new spread. Otherwise both foreground slots must be freed.
                    if (previous.TryGetValue(index, out var page) && page.CanReuse(width, view.Height) &&
                        (visible || !page.HasPriority || spareTransfers > 0))
                        previous.Remove(index);
                    else page = new Page(index);
                    page.Plan(width, view.Height, visible, prepare, next);
                    if (page.HasPriority || (visible && page.Stage is Stage.Queued or Stage.Downloading))
                        spareTransfers--;
                    _window.Add(page);
                }
            }
        }
    }

    private bool ContainsWindowLocked(int index)
    {
        for (int i = 0; i < _window.Count; i++)
            if (_window[i].Index == index) return true;
        return false;
    }

    // Reserve two visible transfers alongside speculative ones so double-page
    // spreads decode and download immediately without waiting behind prefetch work.
    private void Schedule()
    {
        if (_closed) return;
        TryDeliver();
        List<(Page Page, CancellationToken Token, CancellationToken Promotion)>? prefetch = null;
        long remaining = budget;
        int speculativeDecodeCap = Math.Max(1, _workers - 2);
        for (int i = 0; i < _window.Count; i++)
        {
            var page = _window[i];
            bool visible = page.Visible;
            if (!visible && page.Image is { } cached)
            {
                if (page.Size > remaining)
                {
                    cached.Dispose();
                    page.Image = null;
                    page.Stage = Stage.Encoded;
                }
                else remaining -= page.Size;
            }

            if (page.Stage == Stage.Queued && (visible ? _foreground < 2 : _background < _maxBackground))
            {
                if (visible) _foreground++;
                else _background++;
                page.Foreground = visible;
                page.Stage = Stage.Downloading;
                var token = page.Lifetime.Token;
                if (visible) _ = Task.Run(() => FetchAsync(page, true, token, default));
                else
                {
                    page.Promotion = new CancellationTokenSource();
                    (prefetch ??= []).Add((page, token, page.Promotion.Token));
                }
            }
            if (page.Stage != Stage.Encoded || page.Data is not { } bytes) continue;
            if (!page.Decode)
            {
                page.Data = null; // Far pages live only in OnlineImageCache.
                continue;
            }
            if (_decoding >= _workers || (!visible && _speculative >= speculativeDecodeCap)) continue;
            _decoding++;
            if (!visible) _speculative++;
            page.Stage = Stage.Decoding;
            page.Data = null;
            var cancellation = page.Lifetime.Token;
            var (width, height) = (page.Width, page.Height);
            _ = Task.Run(() => DecodeAsync(page, bytes, width, height, visible, cancellation));
        }
        // Enter the shared prefetch queue in reading order. Racing one Task.Run
        // per page could let the third page claim the first two pages' time slots.
        // Only the starts are ordered; no response is awaited here.
        if (prefetch != null)
            _ = Task.Run(() =>
            {
                foreach (var job in prefetch)
                    _ = FetchAsync(job.Page, false, job.Token, job.Promotion);
            });
        for (var i = 0; i < _recent.Count;)
        {
            var page = _recent[i];
            if (page.Size <= remaining)
            {
                remaining -= page.Size;
                i++;
            }
            else
            {
                _recent.RemoveAt(i);
                page.Release();
            }
        }
    }

    private void TryDeliver()
    {
        if (_frame == null) return;
        int visibleCount = 0;
        while (visibleCount < _window.Count && _window[visibleCount].Visible)
        {
            if (_window[visibleCount].Image == null) return;
            visibleCount++;
        }
        if (visibleCount == 0) return;
        var images = new PageImage<T>[visibleCount];
        for (int i = 0; i < visibleCount; i++) images[i] = _window[i].Image!.Share();
        _frame.SetResult(images);
        _frame = null;
    }

    private async Task FetchAsync(Page page, bool visible, CancellationToken token, CancellationToken promotion)
    {
        byte[]? bytes = null;
        Exception? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var priority = visible ? OnlineImagePriority.Visible : OnlineImagePriority.Prefetch;
            bytes = await fetch(page.Index, priority, token, promotion).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }

        lock (_gate)
        {
            if (visible) _foreground--;
            else _background--;
            page.Promotion?.Dispose();
            page.Promotion = null;
            if (!token.IsCancellationRequested)
            {
                page.Foreground = false;
                page.Data = bytes;
                page.Stage = Stage.Encoded;
                if (failure != null) Fail(page, failure);
            }
            Schedule();
        }
    }

    private async Task DecodeAsync(Page page, byte[] data, int width, int height, bool visible, CancellationToken token)
    {
        T? image = null;
        long size = 0;
        Exception? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            image = await decode(page.Index, data, width, height, token).ConfigureAwait(false);
            size = byteCount(image);
        }
        catch (Exception error) { failure = error; }

        bool notifyNeighbor = false;
        lock (_gate)
        {
            _decoding--;
            if (!visible) _speculative--;
            if (token.IsCancellationRequested || failure != null)
            {
                image?.Dispose();
                if (!token.IsCancellationRequested) Fail(page, failure!);
            }
            else
            {
                page.Image = new PageImage<T>(image!);
                page.Size = size;
                page.Stage = Stage.Ready;
                notifyNeighbor = !page.Visible;
            }
            Schedule();
        }
        if (notifyNeighbor) onPageReady?.Invoke();
    }

    private void Fail(Page page, Exception error)
    {
        page.Stage = Stage.Failed;
        if (!page.Visible) return;
        _frame?.TrySetException(error);
        _frame = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _frame?.TrySetCanceled();
            _frame = null;
            foreach (var page in _window) page.Release();
            _window.Clear();
            foreach (var page in _recent) page.Release();
            _recent.Clear();
        }
    }
}
