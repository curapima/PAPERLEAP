namespace PAPERLEAP.Rendering;

public sealed record RenderedPage
{
    private byte[]? _pixels;
    private Func<byte[]>? _pixelFactory;
    private readonly long _sizeBytes;
    private readonly object? _nativeHandle;

    public RenderedPage(int width, int height, int stride, byte[] pixels)
    {
        Width = width;
        Height = height;
        Stride = stride;
        _pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        _sizeBytes = pixels.LongLength;
    }

    private RenderedPage(
        int width,
        int height,
        int stride,
        long sizeBytes,
        object nativeHandle,
        Func<byte[]> pixelFactory)
    {
        Width = width;
        Height = height;
        Stride = stride;
        _sizeBytes = sizeBytes;
        _nativeHandle = nativeHandle;
        _pixelFactory = pixelFactory;
    }

    public static RenderedPage FromNative(
        int width,
        int height,
        int stride,
        object nativeHandle,
        Func<byte[]> pixelFactory)
    {
        ArgumentNullException.ThrowIfNull(nativeHandle);
        ArgumentNullException.ThrowIfNull(pixelFactory);
        return new RenderedPage(width, height, stride, checked((long)stride * height), nativeHandle, pixelFactory);
    }

    public int Width { get; init; }
    public int Height { get; init; }
    public int Stride { get; init; }

    public byte[] Pixels
    {
        get
        {
            var pixels = Volatile.Read(ref _pixels);
            if (pixels is not null)
            {
                return pixels;
            }

            var factory = Volatile.Read(ref _pixelFactory);
            var materialized = factory is not null ? factory() : Array.Empty<byte>();
            var existing = Interlocked.CompareExchange(ref _pixels, materialized, null);
            if (existing is null)
            {
                Volatile.Write(ref _pixelFactory, null);
                return materialized;
            }

            return existing;
        }
        init
        {
            _pixels = value ?? throw new ArgumentNullException(nameof(value));
        }
    }

    public object? NativeHandle => _nativeHandle;

    public long SizeBytes => Volatile.Read(ref _pixels) is { } pixels ? pixels.LongLength : _sizeBytes;

    public bool Equals(RenderedPage? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Width == other.Width
               && Height == other.Height
               && Stride == other.Stride
               && ReferenceEquals(_nativeHandle, other._nativeHandle)
               && ReferenceEquals(Volatile.Read(ref _pixels), Volatile.Read(ref other._pixels));
    }

    public override int GetHashCode() =>
        HashCode.Combine(Width, Height, Stride, _nativeHandle ?? (object?)Volatile.Read(ref _pixels));
}
