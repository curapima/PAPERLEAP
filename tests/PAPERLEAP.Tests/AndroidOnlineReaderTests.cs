using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using Paperleap.Mobile;
using PAPERLEAP.Domain;
using PAPERLEAP.Online;

namespace PAPERLEAP.Tests;

public sealed class AndroidOnlineReaderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class Image(int index, int width) : IDisposable
    {
        public int Index => index;
        public int Width => width;
        public int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    private static ReadingWindow View(int page, bool backward = false, ReaderMode mode = ReaderMode.SinglePage,
        int width = 800) => new(SpreadPlanner.Create(page, 24, mode, true, true), mode, true, true, backward, width, 1200);

    private static Task<Image> Decode(int index, byte[] bytes, int width, int height, CancellationToken token) =>
        Task.FromResult(new Image(index, width));

    [Theory]
    [InlineData(false, false, "11 12 9 13 14 15 16", "11 12 9 13")]
    [InlineData(false, true, "9 8 11 7 6 5 4", "9 8 11 7")]
    [InlineData(true, false, "11 12 9", "11 12 9")]
    [InlineData(true, true, "9 8 11", "9 8 11")]
    public void Window_PrioritizesTwoAheadThenOneBehind(bool metered, bool backward, string fetch, string decode)
    {
        var plan = View(10, backward).Neighbors(24, metered).ToArray();
        Assert.Equal(fetch, string.Join(" ", plan.Select(p => p.Spread.AnchorPage)));
        Assert.Equal(decode, string.Join(" ", plan.Where(p => p.Decode).Select(p => p.Spread.AnchorPage)));
    }

    [Fact]
    public void DoublePageWindow_NormalizesAnchorsAndRespectsCoverAndLastPage()
    {
        var plan = View(4, true, ReaderMode.DoublePage).Neighbors(24, false);
        Assert.Equal([2, 1, 0, 6, 5], plan.SelectMany(p => p.Spread.VisualPages));
        plan = View(22, false, ReaderMode.DoublePage).Neighbors(24, false);
        Assert.Equal([23, 20, 19], plan.SelectMany(p => p.Spread.VisualPages));
    }

    [Fact]
    public async Task BothVisibleImagesAndThreeNeighbors_StartBeforeAnyResponse()
    {
        var starts = new ConcurrentDictionary<int, OnlineImagePriority>();
        var neighbors = new ConcurrentQueue<int>();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(24, false, async (index, priority, token, _) =>
        {
            if (priority == OnlineImagePriority.Prefetch) neighbors.Enqueue(index);
            starts[index] = priority;
            if (starts.Count == 5) allStarted.TrySetResult();
            if (priority == OnlineImagePriority.Visible) await unblock.Task.WaitAsync(token);
            else await Task.Delay(-1, token);
            return [1];
        }, Decode, _ => 1, 8);

        var visible = reader.NavigateAsync(View(1, mode: ReaderMode.DoublePage));
        await allStarted.Task.WaitAsync(Timeout);
        Assert.Equal(OnlineImagePriority.Visible, starts[1]);
        Assert.Equal(OnlineImagePriority.Visible, starts[2]);
        Assert.Equal(3, starts.Values.Count(p => p == OnlineImagePriority.Prefetch));
        Assert.Equal([4, 3, 6], neighbors.ToArray());
        unblock.SetResult();
        var pages = await visible.WaitAsync(Timeout);
        Assert.Equal([2, 1], pages.Select(p => p.Value.Index));
        Assert.All(pages, page => Assert.Equal(400, page.Value.Width));
        foreach (var page in pages) page.Dispose();
    }

    [Fact]
    public async Task QueuedPage_BypassesBusyPrefetchSlotsAndRunningPageSurvivesPromotion()
    {
        var requests = new ConcurrentQueue<(int Index, OnlineImagePriority Priority)>();
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(24, false, async (index, priority, token, _) =>
        {
            requests.Enqueue((index, priority));
            if (requests.Count == 4) busy.TrySetResult();
            if (priority == OnlineImagePriority.Prefetch) await unblock.Task.WaitAsync(token);
            return [1];
        }, Decode, _ => 1, 8);
        using var first = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await busy.Task.WaitAsync(Timeout);
        using var jump = (await reader.NavigateAsync(View(4)).WaitAsync(Timeout)).Single();
        Assert.Contains((4, OnlineImagePriority.Visible), requests);
        var running = reader.NavigateAsync(View(3, true));
        unblock.SetResult();
        using var promoted = (await running.WaitAsync(Timeout)).Single();
        Assert.Equal(3, promoted.Value.Index);
        Assert.Single(requests, r => r.Index == 3);
    }

    [Fact]
    public async Task PromotedPage_SkipsOccupiedBackgroundSlotsWithoutStartingAnotherFetch()
    {
        using var folder = new TestFolder();
        using var stalled = new CancellationTokenSource(Timeout);
        using var slots = new SemaphoreSlim(0);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<int>();
        var requests = new ConcurrentQueue<string>();
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(path);
            if (path.StartsWith("/cover", StringComparison.Ordinal))
            {
                slots.Release();
                await Task.Delay(-1, token);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        }));
        static OnlinePage Page(string name) => new(name, new Uri($"https://example.test/{name}"), 0, 0);
        var covers = Enumerable.Range(0, 4).Select(i =>
            cache.GetAsync("test", Page($"cover{i}"), OnlineImagePriority.Prefetch, stalled.Token)).ToArray();
        for (int i = 0; i < 4; i++) await slots.WaitAsync(stalled.Token);

        using var reader = new OnlineReader<Image>(2, false, (index, priority, token, promotion) =>
        {
            calls.Enqueue(index);
            var result = cache.GetAsync("test", Page(index.ToString()), priority, token, promotion);
            if (index == 1 && !result.IsCompleted) waiting.TrySetResult();
            return result;
        }, Decode, _ => 1, 4);
        using var first = (await reader.NavigateAsync(View(0)).WaitAsync(stalled.Token)).Single();
        await waiting.Task.WaitAsync(stalled.Token);
        using var next = (await reader.NavigateAsync(View(1)).WaitAsync(stalled.Token)).Single();
        Assert.Equal(1, next.Value.Index);
        Assert.Single(requests, path => path == "/1");
        Assert.Single(calls, i => i == 1);
        Assert.All(covers, c => Assert.False(c.IsCompleted));
        stalled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(covers));
    }

    [Fact]
    public async Task TurnAndReturn_SharesDecodedOriginalAcrossAnimationAndEviction()
    {
        var calls = new ConcurrentQueue<int>();
        using var reader = new OnlineReader<Image>(2, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            (index, data, width, height, token) =>
            {
                calls.Enqueue(index);
                return Decode(index, data, width, height, token);
            }, _ => 1, 1);
        var outgoing = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        var original = outgoing.Value;
        using var next = (await reader.NavigateAsync(View(1)).WaitAsync(Timeout)).Single();
        var back = reader.NavigateAsync(View(0, true));
        Assert.True(back.IsCompletedSuccessfully);
        var current = (await back).Single();
        Assert.Same(original, current.Value);
        Assert.Equal([0, 1], calls.Order());
        outgoing.Dispose();
        reader.Dispose();
        Assert.Equal(0, original.Disposals);
        current.Dispose();
        Assert.Equal(1, original.Disposals);
    }

    [Fact]
    public async Task ReversingTwice_ReusesRecentDecodedPagesWithinTheSameBudget()
    {
        var calls = new ConcurrentQueue<int>();
        using var reader = new OnlineReader<Image>(4, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            (index, data, width, height, token) =>
            {
                calls.Enqueue(index);
                return Decode(index, data, width, height, token);
            }, _ => 1, 3);
        foreach (int index in new[] { 0, 1, 2, 3 })
        {
            using var image = (await reader.NavigateAsync(View(index)).WaitAsync(Timeout)).Single();
            Assert.Equal(index, image.Value.Index);
        }
        int previous = 3;
        foreach (int index in new[] { 2, 1, 0, 1, 2, 3 })
        {
            var frame = reader.NavigateAsync(View(index, backward: index < previous));
            previous = index;
            Assert.True(frame.IsCompletedSuccessfully);
            using var image = (await frame).Single();
            Assert.Equal(index, image.Value.Index);
        }
        Assert.Equal([0, 1, 2, 3], calls.Order());
    }

    [Fact]
    public async Task SkippingSlowCover_KeepsItsTransferWhenForegroundHasRoom()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var reader = new OnlineReader<Image>(2, false, async (index, _, token, _) =>
        {
            if (index == 0)
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult(token);
                await release.Task.WaitAsync(token);
            }
            return [1];
        }, Decode, _ => 1, 4);
        var cover = reader.NavigateAsync(View(0));
        var transfer = await started.Task.WaitAsync(Timeout);
        using var second = (await reader.NavigateAsync(View(1)).WaitAsync(Timeout)).Single();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cover.WaitAsync(Timeout));
        Assert.False(transfer.IsCancellationRequested);
        release.SetResult();
        using var first = (await reader.NavigateAsync(View(0, true)).WaitAsync(Timeout)).Single();
        Assert.Equal(0, first.Value.Index);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReadAhead_EvictedLargePageIsPreparedAgainWhenItBecomesNext()
    {
        var images = new ConcurrentQueue<Image>();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(3, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            (index, _, width, _, _) =>
            {
                var image = new Image(index, width);
                images.Enqueue(image);
                if (images.Count == 3) prepared.TrySetResult();
                return Task.FromResult(image);
            }, _ => 1, 1);
        using var first = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await prepared.Task.WaitAsync(Timeout);
        var evicted = images.Single(p => p.Index == 2);
        using var timeout = new CancellationTokenSource(Timeout);
        while (Volatile.Read(ref evicted.Disposals) == 0) await Task.Delay(5, timeout.Token);
        using var second = (await reader.NavigateAsync(View(1)).WaitAsync(Timeout)).Single();
        while (images.Count < 4) await Task.Delay(5, timeout.Token);
        using var last = (await reader.NavigateAsync(View(2)).WaitAsync(Timeout)).Single();
        Assert.Equal([0, 1, 2, 2], images.Select(p => p.Index).Order());
        Assert.Same(images.Last(), last.Value);
    }

    [Fact]
    public async Task SlowDoublePage_DoesNotKeepVisibleSlotsWhenTurningAgainstPrefetchDirection()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var reader = new OnlineReader<Image>(24, false, async (index, priority, token, _) =>
        {
            if (Interlocked.Increment(ref calls) == 5) started.TrySetResult();
            if (index is not (7 or 8) || priority != OnlineImagePriority.Visible) await Task.Delay(-1, token);
            return [1];
        }, Decode, _ => 1, 8);
        var slow = reader.NavigateAsync(View(9, mode: ReaderMode.DoublePage));
        await started.Task.WaitAsync(Timeout);
        var pages = await reader.NavigateAsync(View(7, true, ReaderMode.DoublePage)).WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.WaitAsync(Timeout));
        Assert.Equal([8, 7], pages.Select(p => p.Value.Index));
        foreach (var page in pages) page.Dispose();
    }

    [Fact]
    public async Task EncodedNeighbors_OverlapCurrentHttpRequestAndDoNotRedownloadOnPromotion()
    {
        using var folder = new TestFolder();
        var requests = new ConcurrentQueue<int>();
        var allFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new OnlineImageCache(folder.Path, new StubHandler(async (request, token) =>
        {
            var index = int.Parse(request.RequestUri!.AbsolutePath[1..]);
            requests.Enqueue(index);
            if (index == 0) await release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([(byte)index]) };
        }));
        var neighbors = 0;
        using var reader = new OnlineReader<Image>(7, false, async (index, priority, token, _) =>
        {
            var page = new OnlinePage(index.ToString(), new Uri($"https://example.test/{index}"), 0, 0);
            var bytes = await cache.GetAsync("account", page, priority, token);
            if (index != 0 && Interlocked.Increment(ref neighbors) == 6) allFetched.TrySetResult();
            return bytes;
        }, Decode, _ => 1, 4);
        var current = reader.NavigateAsync(View(0));
        await allFetched.Task.WaitAsync(Timeout);
        Assert.False(current.IsCompleted);
        release.SetResult();
        using var cover = (await current.WaitAsync(Timeout)).Single();
        using var distant = (await reader.NavigateAsync(View(6)).WaitAsync(Timeout)).Single();
        Assert.Equal(6, distant.Value.Index);
        Assert.Equal(Enumerable.Range(0, 7), requests.Order());
    }

    [Fact]
    public async Task DistantJumpAndClose_CancelObsoleteTransfersAndWaitingFrames()
    {
        var started = new ConcurrentDictionary<int, CancellationToken>();
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(24, true, async (index, _, token, _) =>
        {
            started[index] = token;
            if (started.Count == 3) initial.TrySetResult();
            if (started.Count == 7) later.TrySetResult();
            await Task.Delay(-1, token);
            return [1];
        }, Decode, _ => 1, 8);
        var first = reader.NavigateAsync(View(0));
        await initial.Task.WaitAsync(Timeout);
        var last = reader.NavigateAsync(View(16, true));
        await later.Task.WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        Assert.Equal([0, 1, 2, 14, 15, 16, 17], started.Keys.Order());
        foreach (var (index, token) in started) Assert.Equal(index < 3, token.IsCancellationRequested);
        reader.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => last.WaitAsync(Timeout));
        Assert.All(started.Values, token => Assert.True(token.IsCancellationRequested));
    }

    [Fact]
    public async Task Rotation_ReusesActiveTransfersAndDecodesAtNewSpreadWidth()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<int>();
        using var reader = new OnlineReader<Image>(3, false, async (index, _, token, _) =>
        {
            calls.Enqueue(index);
            if (calls.Count == 3) started.TrySetResult();
            await release.Task.WaitAsync(token);
            return [1];
        }, Decode, _ => 1, 4);
        var portrait = reader.NavigateAsync(View(1));
        await started.Task.WaitAsync(Timeout);
        var landscape = reader.NavigateAsync(View(1, mode: ReaderMode.DoublePage, width: 1200));
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => portrait.WaitAsync(Timeout));
        var pages = await landscape.WaitAsync(Timeout);
        Assert.Equal([2, 1], pages.Select(p => p.Value.Index));
        Assert.Equal([0, 1, 2], calls.Order());
        Assert.All(pages, page => Assert.Equal(600, page.Value.Width));
        foreach (var page in pages) page.Dispose();
    }

    [Fact]
    public async Task CachedNeighbor_TransfersOwnershipOnceAndReplansAfterResize()
    {
        var images = new ConcurrentBag<Image>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(24, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            (index, _, width, _, _) =>
            {
                var image = new Image(index, width);
                images.Add(image);
                if (images.Count == 4) ready.TrySetResult();
                return Task.FromResult(image);
            }, _ => 1, 4);

        using var first = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await ready.Task.WaitAsync(Timeout);
        var predicted = images.Single(p => p.Index == 1);
        using var next = (await reader.NavigateAsync(View(1)).WaitAsync(Timeout)).Single();
        Assert.Same(predicted, next.Value);
        using var resized = (await reader.NavigateAsync(View(2, width: 1200)).WaitAsync(Timeout)).Single();
        Assert.Equal(1200, resized.Value.Width);
        reader.Dispose();
        Assert.Equal(0, first.Value.Disposals);
        Assert.Equal(0, next.Value.Disposals);
        Assert.Equal(0, resized.Value.Disposals);
    }

    [Fact]
    public async Task VisibleFailure_CanRetryWithoutWaitingForOtherPages()
    {
        var calls = 0;
        using var reader = new OnlineReader<Image>(24, false, async (index, _, token, _) =>
        {
            if (index != 0) await Task.Delay(-1, token);
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidDataException();
            return [1];
        }, Decode, _ => 1, 4);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.NavigateAsync(View(0)).WaitAsync(Timeout));
        using var page = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        Assert.Equal(0, page.Value.Index);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OversizedPrediction_IsReleasedAndDoesNotPreventVisibleDecode()
    {
        var prediction = new Image(1, 800);
        var decoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var reader = new OnlineReader<Image>(2, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            (index, _, width, _, _) =>
            {
                if (index == 1 && Interlocked.Increment(ref calls) == 1)
                {
                    decoded.SetResult();
                    return Task.FromResult(prediction);
                }
                return Task.FromResult(new Image(index, width));
            }, _ => 2, 1);
        using var cover = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await decoded.Task.WaitAsync(Timeout);
        using var timeout = new CancellationTokenSource(Timeout);
        while (Volatile.Read(ref prediction.Disposals) == 0) await Task.Delay(5, timeout.Token);
        using var visible = (await reader.NavigateAsync(View(1)).WaitAsync(Timeout)).Single();
        Assert.NotSame(prediction, visible.Value);
        Assert.Equal(1, prediction.Disposals);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TryPeek_SharesReadyNeighborLeasesAndSignalsNeighborReady()
    {
        var readyCount = 0;
        var neighborReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(10, false, (_, _, _, _) => Task.FromResult<byte[]>([1]),
            Decode, _ => 1, 8, onPageReady: () =>
            {
                if (Interlocked.Increment(ref readyCount) >= 2) neighborReady.TrySetResult();
            });

        using var current = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await neighborReady.Task.WaitAsync(Timeout);

        var nextSpread = SpreadPlanner.Create(1, 10, ReaderMode.SinglePage, true, true);
        Assert.True(reader.TryPeek(nextSpread, 800, 1200, out var peeked));
        Assert.Single(peeked);
        Assert.Equal(1, peeked[0].Value.Index);
        // Wrong viewport width must not reuse mismatched bitmaps.
        Assert.False(reader.TryPeek(nextSpread, 1200, 1200, out _));

        // Advancing to the peeked page shares the exact same underlying image instance.
        var turn = reader.NavigateAsync(View(1));
        Assert.True(turn.IsCompletedSuccessfully);
        using var next = (await turn).Single();
        Assert.Same(peeked[0].Value, next.Value);
        peeked[0].Dispose();
        Assert.Equal(0, next.Value.Disposals);
    }

    [Fact]
    public async Task ExtendedUnmeteredConfig_OverlapsSixPrefetchesWhileMeteredStaysCapped()
    {
        var started = new ConcurrentDictionary<int, OnlineImagePriority>();
        var sixStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new OnlineReader<Image>(24, false, async (index, priority, token, _) =>
        {
            started[index] = priority;
            if (priority == OnlineImagePriority.Prefetch &&
                started.Values.Count(p => p == OnlineImagePriority.Prefetch) == 6)
                sixStarted.TrySetResult();
            if (priority == OnlineImagePriority.Prefetch) await Task.Delay(-1, token);
            return [1];
        }, Decode, _ => 1, 16, maxBackground: 6, ahead: 10, decodeAhead: 5, recentCapacity: 16);

        using var first = (await reader.NavigateAsync(View(0)).WaitAsync(Timeout)).Single();
        await sixStarted.Task.WaitAsync(Timeout);
        Assert.Equal(6, started.Values.Count(p => p == OnlineImagePriority.Prefetch));

        // Metered sources still keep a 2-spread forward window even when configured with deeper limits.
        var meteredPlan = View(10).Neighbors(24, metered: true, ahead: 10, decodeAhead: 5);
        Assert.Equal([11, 12, 9], meteredPlan.Select(p => p.Spread.AnchorPage));
    }
}
