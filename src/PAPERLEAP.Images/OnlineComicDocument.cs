using System.IO;
using PAPERLEAP.Domain;
using PAPERLEAP.Online;

namespace PAPERLEAP.Rendering.Images;

/// <summary>A chapter is a lazy paged document; metadata access never performs network I/O.</summary>
public sealed class OnlineComicDocument : IPagedDocument
{
    private readonly string _sourceId;
    private readonly OnlinePage[] _pages;
    private readonly PageMetadata[] _metadata;
    private readonly OnlineImageCache _cache;
    private bool _disposed;

    public string FilePath { get; }
    public DocumentSnapshot Snapshot { get; }
    public bool SupportsRenderCancellation => true;
    public bool SupportsConcurrentRendering => true;
    public bool SupportsIsolatedPrefetchHandle => false;

    public OnlineComicDocument(
        string sourceId,
        string comicId,
        string chapterId,
        IReadOnlyList<OnlinePage> pages,
        OnlineImageCache cache)
    {
        if (pages.Count is 0 or > 10000) throw new InvalidDataException("章节页数无效。");
        _sourceId = sourceId;
        _pages = pages.ToArray();
        _cache = cache;
        FilePath = $"online://{Uri.EscapeDataString(sourceId)}/{Uri.EscapeDataString(comicId)}/{Uri.EscapeDataString(chapterId)}";
        _metadata = pages.Select((p, i) => new PageMetadata(i,
            p.Width > 0 && p.Height > 0 ? new PageSize(p.Width, p.Height) : new PageSize(1000, 1400))).ToArray();
        Snapshot = new DocumentSnapshot(FilePath, 0, DateTime.UnixEpoch, _metadata);
    }

    public async Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)request.PageIndex >= (uint)_pages.Length) throw new ArgumentOutOfRangeException(nameof(request));
        request.Region.Validate();
        var data = await _cache.GetAsync(_sourceId, _pages[request.PageIndex], cancellationToken).ConfigureAwait(false);
        try
        {
            // Avoid redundant Task.Run queueing when already executing on a worker/ThreadPool thread.
            if (SynchronizationContext.Current is not null)
            {
                return await Task.Run(() => Decode(data, request, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }

            return Decode(data, request, cancellationToken);
        }
        catch (CorruptImageException exception)
        {
            await _cache.InvalidateAsync(_sourceId, _pages[request.PageIndex], cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException("漫画源返回的图片无法解码，请重试加载。", exception);
        }
    }

    private RenderedPage Decode(byte[] data, RenderRequest request, CancellationToken cancellationToken)
    {
        var page = FastImageDecoder.DecodeOnlineBytes(data, request, cancellationToken, out var naturalSize);
        _metadata[request.PageIndex] = new PageMetadata(request.PageIndex, naturalSize);
        return page;
    }

    public void Dispose() => _disposed = true;
}
