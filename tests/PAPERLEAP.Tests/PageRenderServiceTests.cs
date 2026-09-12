using System.Collections.Concurrent;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;

namespace PAPERLEAP.Tests;

public sealed class PageRenderServiceTests
{
    [Fact]
    public async Task SameRequest_IsRenderedOnceAndThenCached()
    {
        using var document = new FakeDocument();
        await using var renderer = new PageRenderService(document, 32 * 1024 * 1024);
        var request = RenderRequest.FullPage(0, 400);

        var first = renderer.GetAsync(request, CancellationToken.None);
        var second = renderer.GetAsync(request, CancellationToken.None);
        var outcomes = await Task.WhenAll(first, second);
        var cached = await renderer.GetAsync(request, CancellationToken.None);

        Assert.Equal(1, document.RenderCount);
        Assert.All(outcomes, outcome => Assert.False(outcome.CacheHit));
        Assert.True(cached.CacheHit);
        Assert.Equal(1, renderer.CacheStatistics.Count);
        Assert.True(renderer.CacheStatistics.HitRate > 0);
    }

    [Fact]
    public async Task VisibleRequest_JumpsAheadOfQueuedBackgroundRequest()
    {
        using var document = new FakeDocument(blockFirstRender: true);
        await using var renderer = new PageRenderService(document, 32 * 1024 * 1024);

        var first = renderer.GetAsync(
            RenderRequest.FullPage(0, 400, RenderPriority.Immediate),
            CancellationToken.None);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var background = renderer.GetAsync(
            RenderRequest.FullPage(1, 400, RenderPriority.Background),
            CancellationToken.None);
        var visible = renderer.GetAsync(
            RenderRequest.FullPage(2, 400, RenderPriority.Immediate),
            CancellationToken.None);

        document.ReleaseFirstRender.TrySetResult();
        await Task.WhenAll(first, background, visible);

        Assert.Equal(new[] { 0, 2, 1 }, document.RenderOrder);
    }

    [Fact]
    public async Task CanceledQueuedRequest_DoesNotPoisonLaterRequest()
    {
        using var document = new FakeDocument(blockFirstRender: true);
        await using var renderer = new PageRenderService(document, 32 * 1024 * 1024);
        var first = renderer.GetAsync(
            RenderRequest.FullPage(0, 400, RenderPriority.Immediate),
            CancellationToken.None);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        using var cancellation = new CancellationTokenSource();
        var canceled = renderer.GetAsync(
            RenderRequest.FullPage(1, 400, RenderPriority.Background),
            cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        document.ReleaseFirstRender.TrySetResult();
        await first;
        var retried = await renderer.GetAsync(
            RenderRequest.FullPage(1, 400, RenderPriority.Immediate),
            CancellationToken.None);

        Assert.Equal(4, retried.Page.Width);
        Assert.Equal(1, document.RenderOrder.Count(page => page == 1));
    }

    [Fact]
    public async Task CanceledWaiter_DoesNotDiscardRenderThatAlreadyStarted()
    {
        using var document = new FakeDocument(blockFirstRender: true);
        await using var renderer = new PageRenderService(document, 32 * 1024 * 1024);
        var request = RenderRequest.FullPage(0, 400, RenderPriority.Immediate);
        using var cancellation = new CancellationTokenSource();

        var canceledWaiter = renderer.GetAsync(request, cancellation.Token);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWaiter);

        var replacementWaiter = renderer.GetAsync(request, CancellationToken.None);
        document.ReleaseFirstRender.TrySetResult();
        await replacementWaiter;
        var cached = await renderer.GetAsync(request, CancellationToken.None);

        Assert.Equal(1, document.RenderCount);
        Assert.True(cached.CacheHit);
    }

    [Fact]
    public async Task SeedCache_MakesIsolatedPrefetchAvailableWithoutForegroundRender()
    {
        using var document = new FakeDocument();
        await using var renderer = new PageRenderService(document, 32 * 1024 * 1024);
        var request = RenderRequest.FullPage(1, 400, RenderPriority.Prefetch);
        var page = new RenderedPage(4, 4, 16, new byte[64]);

        renderer.SeedCache(request, page);
        var cached = await renderer.GetAsync(
            request with { Priority = RenderPriority.Immediate },
            CancellationToken.None);

        Assert.True(cached.CacheHit);
        Assert.Same(page, cached.Page);
        Assert.Equal(0, document.RenderCount);
    }

    [Fact]
    public async Task AbandonedCancellableRender_ReleasesWorkerForLatestPage()
    {
        using var document = new FakeDocument(blockFirstRender: true, supportsCancellation: true);
        await using var renderer = new PageRenderService(document);
        using var cancellation = new CancellationTokenSource();
        var old = renderer.GetAsync(RenderRequest.FullPage(0, 400), cancellation.Token);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);

        // The old page is deliberately never released. The new page must still finish.
        var latest = await renderer.GetAsync(RenderRequest.FullPage(2, 400), default)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, latest.Request.PageIndex);
        var retry = await renderer.GetAsync(RenderRequest.FullPage(0, 400), default);
        Assert.False(retry.CacheHit);
    }

    [Fact]
    public async Task CancellableRender_WithAnotherConsumer_IsNotAbandoned()
    {
        using var document = new FakeDocument(blockFirstRender: true, supportsCancellation: true);
        await using var renderer = new PageRenderService(document);
        using var cancellation = new CancellationTokenSource();
        var request = RenderRequest.FullPage(0, 400);
        var first = renderer.GetAsync(request, cancellation.Token);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = renderer.GetAsync(request, default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        document.ReleaseFirstRender.TrySetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, document.RenderCount);
    }

    [Fact]
    public async Task CancelledQueuedOperations_AreRemovedWithoutBeingRequestedAgain()
    {
        using var document = new FakeDocument(blockFirstRender: true);
        await using var renderer = new PageRenderService(document);
        var first = renderer.GetAsync(RenderRequest.FullPage(0, 400), default);
        await document.FirstRenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();
        var queued = renderer.GetAsync(RenderRequest.FullPage(1, 400), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        // Same priority: the worker must drain the cancelled entry before this marker.
        var marker = renderer.GetAsync(RenderRequest.FullPage(2, 400), default);
        document.ReleaseFirstRender.TrySetResult();
        await Task.WhenAll(first, marker);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (renderer.PendingCount > 0) await Task.Delay(5, deadline.Token);
        Assert.Equal(0, renderer.PendingCount);
        Assert.DoesNotContain(1, document.RenderOrder);
    }

    private sealed class FakeDocument : IPagedDocument
    {
        private readonly bool _blockFirstRender;
        private int _renderCount;

        public FakeDocument(bool blockFirstRender = false, bool supportsCancellation = false)
        {
            SupportsRenderCancellation = supportsCancellation;
            _blockFirstRender = blockFirstRender;
            Snapshot = new DocumentSnapshot(
                "fake.pdf",
                0,
                DateTime.UnixEpoch,
                Enumerable.Range(0, 3)
                    .Select(index => new PageMetadata(index, new PageSize(200, 300)))
                    .ToArray());
        }

        public string FilePath => Snapshot.FilePath;
        public DocumentSnapshot Snapshot { get; }
        public bool SupportsRenderCancellation { get; }
        public int RenderCount => Volatile.Read(ref _renderCount);
        public ConcurrentQueue<int> RenderOrder { get; } = new();
        public TaskCompletionSource FirstRenderStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstRender { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RenderedPage> RenderAsync(
            RenderRequest request,
            CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _renderCount);
            RenderOrder.Enqueue(request.PageIndex);
            if (_blockFirstRender && count == 1)
            {
                FirstRenderStarted.TrySetResult();
                await ReleaseFirstRender.Task.WaitAsync(cancellationToken);
            }

            return new RenderedPage(4, 4, 16, new byte[64]);
        }

        public void Dispose()
        {
        }
    }
}
