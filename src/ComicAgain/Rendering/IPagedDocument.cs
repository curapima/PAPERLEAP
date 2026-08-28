using ComicAgain.Domain;

namespace ComicAgain.Rendering;

public interface IPagedDocument : IDisposable
{
    string FilePath { get; }
    DocumentSnapshot Snapshot { get; }
    int PageCount => Snapshot.PageCount;
    PageSize GetPageSize(int pageIndex) => Snapshot.Pages[pageIndex].Size;
    Task WarmPageMetadataAsync(int startPageIndex, CancellationToken cancellationToken) =>
        Task.CompletedTask;
    Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken);
}
