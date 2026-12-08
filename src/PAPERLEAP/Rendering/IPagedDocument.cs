using PAPERLEAP.Domain;

namespace PAPERLEAP.Rendering;

public interface IPagedDocument : IDisposable
{
    string FilePath { get; }
    DocumentSnapshot Snapshot { get; }
    int PageCount => Snapshot.PageCount;
    // Native backends finish an active render for reuse. Network backends can
    // release their worker as soon as navigation removes the last consumer.
    bool SupportsRenderCancellation => false;
    bool SupportsConcurrentRendering => false;
    // Opening a second handle only benefits single-threaded backends whose instances do not
    // contend on a process-global native lock.
    bool SupportsIsolatedPrefetchHandle => !SupportsConcurrentRendering;
    PageSize GetPageSize(int pageIndex) => Snapshot.Pages[pageIndex].Size;
    Task WarmPageMetadataAsync(int startPageIndex, CancellationToken cancellationToken) =>
        Task.CompletedTask;
    Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken);
}
