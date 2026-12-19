using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;

namespace PAPERLEAP.Online;

/// <summary>
/// Owned by one reader on the dispatcher. Keep overlapping transfers across page turns.
/// Only the nearest spreads occupy the decoded cache, and none wait on each other.
/// </summary>
internal sealed class OnlineReadingPrefetch(OnlineComicDocument document, PageRenderService renderer)
{
    private readonly Dictionary<int, PendingSpread> _pending = new();

    public void Update(int current, ReaderMode mode, bool coverSingle, bool backward, PageLayoutSettings layout)
    {
        var count = document.Snapshot.PageCount;
        var ahead = document.HasImageQuota ? 2 : 6;
        var plan = new List<(PageSpread Spread, bool Decode)>();

        int Step(int page, bool reverse) => reverse
            ? SpreadPlanner.PreviousAnchor(page, mode, coverSingle)
            : SpreadPlanner.NextAnchor(page, count, mode, coverSingle);

        // Widths are determined by the two page sizes, independent of their visual order.
        PageSpread Spread(int page) => SpreadPlanner.Create(page, count, mode, false, coverSingle);
        var anchor = current;
        for (var distance = 1; distance <= ahead; distance++)
        {
            var next = Step(anchor, backward);
            if (next == anchor) break;
            plan.Add((Spread(next), distance <= 3));
            anchor = next;
        }

        var behind = Step(current, !backward);
        if (behind != current)
        {
            plan.Insert(Math.Min(2, plan.Count), (Spread(behind), true));
        }

        // Do not abandon a just-promoted page between navigation and its visible render.
        foreach (var (index, pending) in _pending.ToArray())
        {
            if (index == current || plan.Any(p => p.Spread.AnchorPage == index &&
                p.Spread.VisualPages.Count == pending.Pages.Count)) continue;
            _pending.Remove(index);
            pending.Cancel();
        }

        foreach (var (spread, decode) in plan)
        {
            if (!_pending.TryGetValue(spread.AnchorPage, out var pending))
            {
                pending = new PendingSpread(document, spread.VisualPages);
                _pending.Add(spread.AnchorPage, pending);
            }

            if (decode) pending.PrepareBitmap(renderer, layout);
        }
    }

    public void Cancel()
    {
        foreach (var pending in _pending.Values) pending.Cancel();
        _pending.Clear();
    }

    private sealed class PendingSpread
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task<bool> _ready;
        private volatile PageLayoutSettings? _layout;
        public IReadOnlyList<int> Pages { get; }

        public PendingSpread(OnlineComicDocument document, IReadOnlyList<int> pages)
        {
            Pages = pages;
            _ready = FetchAsync(document, _lifetime.Token);
        }

        private async Task<bool> FetchAsync(OnlineComicDocument document, CancellationToken token)
        {
            try
            {
                await Task.WhenAll(Pages.Select(i => document.PrefetchPageAsync(i, token))).ConfigureAwait(false);
                return true;
            }
            catch (Exception)
            {
                // A missing or cancelled spread must not stop other pages or trigger a retry loop.
                return false;
            }
        }

        public void PrepareBitmap(PageRenderService renderer, PageLayoutSettings layout)
        {
            if (_layout == layout) return;
            _layout = layout;
            _ = RenderAsync(renderer, layout, _lifetime.Token);
        }

        private async Task RenderAsync(PageRenderService renderer, PageLayoutSettings layout, CancellationToken token)
        {
            try
            {
                if (!await _ready.ConfigureAwait(false) || token.IsCancellationRequested ||
                    !ReferenceEquals(layout, _layout)) return;
                var sizes = Pages.Select(i => renderer.Snapshot.Pages[i].Size).ToArray();
                var sizesOnScreen = layout.Calculate(sizes);
                await Task.WhenAll(Pages.Select((page, i) => renderer.GetAsync(
                    RenderRequest.ForReader(page, sizesOnScreen[i].PixelWidth, sizesOnScreen[i].Height,
                        layout, RenderPriority.Prefetch), token)))
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Only a visible render should surface an error to the reader.
            }
        }

        public void Cancel()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }
}
