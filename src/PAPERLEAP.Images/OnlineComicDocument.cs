using System.IO;
using PAPERLEAP.Domain;
using PAPERLEAP.Online;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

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

    public OnlineComicDocument(string sourceId, string comicId, string chapterId,
        IReadOnlyList<OnlinePage> pages, OnlineImageCache cache)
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
        try { return await Task.Run(() => Decode(data, request, cancellationToken), cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is UnknownImageFormatException or InvalidImageContentException)
        {
            await _cache.InvalidateAsync(_sourceId, _pages[request.PageIndex], cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException("漫画源返回的图片无法解码，请重试加载。", exception);
        }
    }

    private RenderedPage Decode(byte[] data, RenderRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = Image.Identify(data);
        if ((long)info.Width * info.Height > 100_000_000)
            throw new InvalidDataException("在线图片尺寸过大，无法安全解码。");
        _metadata[request.PageIndex] = new PageMetadata(request.PageIndex, new PageSize(info.Width, info.Height));
        var region = request.Region;
        var cropWidth = Math.Max(1, (int)Math.Round(info.Width * region.Width));
        var cropHeight = Math.Max(1, (int)Math.Round(info.Height * region.Height));
        var cropX = Math.Clamp((int)Math.Round(info.Width * region.X), 0, info.Width - 1);
        var cropY = Math.Clamp((int)Math.Round(info.Height * region.Y), 0, info.Height - 1);
        cropWidth = Math.Min(cropWidth, info.Width - cropX);
        cropHeight = Math.Min(cropHeight, info.Height - cropY);
        var width = Math.Clamp((int)Math.Ceiling(Math.Clamp(request.TargetPixelWidth, 128, 262144) * region.Width), 1, 12288);
        var height = Math.Max(1, (int)Math.Ceiling(width * (double)cropHeight / cropWidth));
        if ((long)width * height > 36_000_000)
        {
            var scale = Math.Sqrt(36_000_000d / ((long)width * height));
            width = Math.Max(1, (int)(width * scale));
            height = Math.Max(1, (int)(height * scale));
        }
        using var image = Image.Load<Bgra32>(new DecoderOptions { MaxFrames = 1 }, data);
        cancellationToken.ThrowIfCancellationRequested();
        image.Mutate(context => context.Crop(new Rectangle(cropX, cropY, cropWidth, cropHeight))
            .Resize(width, height));
        var pixels = new byte[checked(width * height * 4)];
        image.CopyPixelDataTo(pixels);
        cancellationToken.ThrowIfCancellationRequested();
        return new RenderedPage(width, height, width * 4, pixels);
    }

    public void Dispose() => _disposed = true;
}
