namespace ComicAgain.Rendering;

public interface IPagedDocument : IDisposable
{
    string FilePath { get; }
    DocumentSnapshot Snapshot { get; }
    int PageCount => Snapshot.PageCount;
    Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken);
}
