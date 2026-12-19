using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;
using SkiaSharp;

namespace PAPERLEAP.Rendering.Images;

internal sealed class CorruptImageException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Zero-copy native image decoding using Windows WIC (with DCT scaling) and SkiaSharp
/// (native libjpeg-turbo / libwebp / libpng with AVX2 SIMD). Returns frozen BitmapSource
/// handles wrapped in RenderedPage with lazy BGRA32 extraction so WPF never allocates LOH buffers.
/// </summary>
internal static class FastImageDecoder
{
    public const int MaxFullPageDimension = 12_288;
    public const int MaxVirtualPageDimension = 262_144;
    public const long MaxRenderPixels = 36_000_000;
    public const long MaxSourcePixels = 100_000_000;

    public static PageSize ReadDimensionsWithFallback(Stream stream, int pageIndex)
    {
        if (FastImageHeaderReader.TryReadDimensions(stream, out var fastSize))
        {
            return fastSize;
        }

        try
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
            {
                throw new InvalidDataException();
            }

            return new PageSize(frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException($"无法读取第 {pageIndex + 1} 张图片。", exception);
        }
    }

    public static BitmapSource DecodeThumbnailStream(Stream stream, int maxPixelWidth)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.DecodePixelWidth = Math.Max(64, maxPixelWidth);
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public static RenderedPage DecodeWicStream(
        Stream stream,
        PageSize pageSize,
        RenderRequest request,
        CancellationToken cancellationToken)
    {
        var (fullWidth, fullHeight, outputWidth, outputHeight) = ComputeTargetDimensions(pageSize, request);
        if (request.UseNativeImage((int)pageSize.Width, (int)pageSize.Height, outputWidth, outputHeight))
        {
            fullWidth = (int)pageSize.Width;
            fullHeight = (int)pageSize.Height;
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;

        // For full-page or downscaled decodes, let WIC perform native DCT/hardware scaling directly
        // into the target dimensions in a single pass. Avoid requesting giant virtual decode widths
        // on zoomed sub-regions: decode at native resolution and crop first instead.
        if (request.Region.IsFull || fullWidth <= pageSize.Width)
        {
            bitmap.DecodePixelWidth = fullWidth;
            bitmap.DecodePixelHeight = fullHeight;
        }

        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        cancellationToken.ThrowIfCancellationRequested();

        BitmapSource result = bitmap;
        if (request.Region.IsFull)
        {
            if (bitmap.PixelWidth != fullWidth || bitmap.PixelHeight != fullHeight)
            {
                result = new TransformedBitmap(
                    bitmap,
                    new ScaleTransform(
                        fullWidth / (double)bitmap.PixelWidth,
                        fullHeight / (double)bitmap.PixelHeight));
                result.Freeze();
            }

            outputWidth = fullWidth;
            outputHeight = fullHeight;
        }
        else
        {
            var decodedWidth = bitmap.PixelWidth;
            var decodedHeight = bitmap.PixelHeight;
            var cropX = Math.Clamp((int)Math.Round(decodedWidth * request.Region.X), 0, decodedWidth - 1);
            var cropY = Math.Clamp((int)Math.Round(decodedHeight * request.Region.Y), 0, decodedHeight - 1);
            var cropW = Math.Clamp((int)Math.Ceiling(decodedWidth * request.Region.Width), 1, decodedWidth - cropX);
            var cropH = Math.Clamp((int)Math.Ceiling(decodedHeight * request.Region.Height), 1, decodedHeight - cropY);

            if (cropX != 0 || cropY != 0 || cropW != decodedWidth || cropH != decodedHeight)
            {
                result = new CroppedBitmap(result, new Int32Rect(cropX, cropY, cropW, cropH));
                result.Freeze();
            }

            if (result.PixelWidth != outputWidth || result.PixelHeight != outputHeight)
            {
                result = new TransformedBitmap(
                    result,
                    new ScaleTransform(
                        outputWidth / (double)result.PixelWidth,
                        outputHeight / (double)result.PixelHeight));
                result.Freeze();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (request.EnhanceMonochrome && (long)outputWidth * outputHeight <= MonochromeEnhancer.MaxPixels)
        {
            result = EnhanceWicBitmap(result, cancellationToken);
        }

        return WrapFrozenBitmap(result, outputWidth, outputHeight);
    }

    private static BitmapSource EnhanceWicBitmap(BitmapSource source, CancellationToken cancellationToken)
    {
        var gray8 = source.Format == PixelFormats.Gray8;
        var bitmap = gray8 || source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * (gray8 ? 1 : 4);
        var pixels = ArrayPool<byte>.Shared.Rent(checked(stride * height));
        try
        {
            bitmap.CopyPixels(pixels, stride, 0);
            if (!MonochromeEnhancer.Apply(pixels, width, height, stride, gray8, cancellationToken)) return source;

            var result = BitmapSource.Create(width, height, source.DpiX, source.DpiY, bitmap.Format, null, pixels, stride);
            result.Freeze();
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    public static RenderedPage DecodeOnlineBytes(
        byte[] data,
        RenderRequest request,
        CancellationToken cancellationToken,
        out PageSize naturalSize)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Fast path: Windows native WIC for JPEG/PNG/BMP/GIF (zero extra native buffers, DCT downscale).
        // Route WebP directly to native SkiaSharp/libwebp so we never depend on optional OS codecs.
        if (!FastImageHeaderReader.IsWebP(data)
            && FastImageHeaderReader.TryReadDimensions(data, out var fastSize))
        {
            if ((long)fastSize.Width * (long)fastSize.Height > MaxSourcePixels)
            {
                throw new InvalidDataException("在线图片尺寸过大，无法安全解码。");
            }

            try
            {
                using var stream = new MemoryStream(data, writable: false);
                naturalSize = fastSize;
                return DecodeWicStream(stream, fastSize, request, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                                              and not OutOfMemoryException
                                              and not InvalidDataException)
            {
                // Fall through to native SkiaSharp decoder for exotic sub-formats or ICC quirks.
            }
        }

        return DecodeSkiaBytes(data, request, cancellationToken, out naturalSize);
    }

    public static RenderedPage DecodeSkiaBytes(
        byte[] data,
        RenderRequest request,
        CancellationToken cancellationToken,
        out PageSize naturalSize)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            using var skData = SKData.Create(pinned.AddrOfPinnedObject(), data.Length);
            using var codec = SKCodec.Create(skData)
                ?? throw new CorruptImageException("漫画源返回的图片无法解码，请重试加载。");

            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
            {
                throw new CorruptImageException("漫画源返回的图片无法解码，请重试加载。");
            }

            if ((long)info.Width * info.Height > MaxSourcePixels)
            {
                throw new InvalidDataException("在线图片尺寸过大，无法安全解码。");
            }

            naturalSize = new PageSize(info.Width, info.Height);
            var region = request.Region;
            var cropWidth = Math.Max(1, (int)Math.Round(info.Width * region.Width));
            var cropHeight = Math.Max(1, (int)Math.Round(info.Height * region.Height));
            var cropX = Math.Clamp((int)Math.Round(info.Width * region.X), 0, info.Width - 1);
            var cropY = Math.Clamp((int)Math.Round(info.Height * region.Y), 0, info.Height - 1);
            cropWidth = Math.Min(cropWidth, info.Width - cropX);
            cropHeight = Math.Min(cropHeight, info.Height - cropY);

            var targetWidth = Math.Clamp(
                (int)Math.Ceiling(Math.Clamp(request.TargetPixelWidth, 128, MaxVirtualPageDimension) * region.Width),
                1,
                MaxFullPageDimension);
            var targetHeight = Math.Max(1, request.ResolvePixelHeight(
                (int)Math.Ceiling(targetWidth * (double)cropHeight / cropWidth)));
            if (request.UseNativeImage(info.Width, info.Height, targetWidth, targetHeight))
            {
                targetWidth = info.Width;
                targetHeight = info.Height;
            }
            if ((long)targetWidth * targetHeight > MaxRenderPixels)
            {
                var scale = Math.Sqrt(MaxRenderPixels / (double)((long)targetWidth * targetHeight));
                targetWidth = Math.Max(1, (int)(targetWidth * scale));
                targetHeight = Math.Max(1, (int)(targetHeight * scale));
            }

            // Use native codec scaled decoding (JPEG DCT / libwebp native downscale) when downscaling full pages.
            var decodeWidth = info.Width;
            var decodeHeight = info.Height;
            if (region.IsFull && targetWidth < info.Width)
            {
                var scaled = codec.GetScaledDimensions((float)targetWidth / info.Width);
                if (scaled.Width >= targetWidth && scaled.Height >= targetHeight)
                {
                    decodeWidth = scaled.Width;
                    decodeHeight = scaled.Height;
                }
            }

            var decodeInfo = new SKImageInfo(decodeWidth, decodeHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var decoded = new SKBitmap(decodeInfo);
            var codecResult = codec.GetPixels(decodeInfo, decoded.GetPixels());
            if (codecResult != SKCodecResult.Success && codecResult != SKCodecResult.IncompleteInput)
            {
                throw new CorruptImageException("漫画源返回的图片无法解码，请重试加载。");
            }

            cancellationToken.ThrowIfCancellationRequested();

            SKBitmap sourceForScale = decoded;
            SKBitmap? cropped = null;
            try
            {
                if (!region.IsFull)
                {
                    var subset = new SKRectI(cropX, cropY, cropX + cropWidth, cropY + cropHeight);
                    cropped = new SKBitmap();
                    if (!decoded.ExtractSubset(cropped, subset))
                    {
                        throw new CorruptImageException("漫画源返回的图片无法解码，请重试加载。");
                    }

                    sourceForScale = cropped;
                }

                if (sourceForScale.Width == targetWidth && sourceForScale.Height == targetHeight)
                {
                    return WrapSkiaBitmap(sourceForScale, request, cancellationToken);
                }

                var targetInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var resized = new SKBitmap(targetInfo);
                var sampling = targetWidth < sourceForScale.Width
                    ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                    : new SKSamplingOptions(SKCubicResampler.CatmullRom);
                if (!sourceForScale.ScalePixels(resized, sampling))
                {
                    throw new CorruptImageException("漫画源返回的图片无法解码，请重试加载。");
                }

                cancellationToken.ThrowIfCancellationRequested();
                return WrapSkiaBitmap(resized, request, cancellationToken);
            }
            finally
            {
                cropped?.Dispose();
            }
        }
        finally
        {
            pinned.Free();
        }
    }

    private static (int FullWidth, int FullHeight, int OutputWidth, int OutputHeight) ComputeTargetDimensions(
        PageSize pageSize,
        RenderRequest request)
    {
        var maxVirtualWidth = request.Region.IsFull ? MaxFullPageDimension : MaxVirtualPageDimension;
        var fullWidth = Math.Clamp(request.TargetPixelWidth, 128, maxVirtualWidth);
        var fullHeight = Math.Clamp(
            request.ResolvePixelHeight((int)Math.Ceiling(fullWidth * pageSize.Height / Math.Max(pageSize.Width, 1))),
            1,
            MaxVirtualPageDimension);
        var outputWidth = Math.Max(1, (int)Math.Ceiling(fullWidth * request.Region.Width));
        var outputHeight = Math.Max(1, (int)Math.Ceiling(fullHeight * request.Region.Height));
        var pixelCount = (long)outputWidth * outputHeight;
        if (pixelCount > MaxRenderPixels)
        {
            var scale = Math.Sqrt(MaxRenderPixels / (double)pixelCount);
            fullWidth = Math.Max(1, (int)(fullWidth * scale));
            fullHeight = Math.Max(1, (int)(fullHeight * scale));
            outputWidth = Math.Max(1, (int)Math.Ceiling(fullWidth * request.Region.Width));
            outputHeight = Math.Max(1, (int)Math.Ceiling(fullHeight * request.Region.Height));
        }

        if (!request.Region.IsFull)
        {
            var cropX = Math.Clamp((int)Math.Round(fullWidth * request.Region.X), 0, fullWidth - 1);
            var cropY = Math.Clamp((int)Math.Round(fullHeight * request.Region.Y), 0, fullHeight - 1);
            outputWidth = Math.Min(outputWidth, fullWidth - cropX);
            outputHeight = Math.Min(outputHeight, fullHeight - cropY);
        }

        return (fullWidth, fullHeight, outputWidth, outputHeight);
    }

    private static RenderedPage WrapSkiaBitmap(SKBitmap bitmap, RenderRequest request, CancellationToken cancellationToken)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (request.EnhanceMonochrome)
        {
            MonochromeEnhancer.Apply(bitmap.GetPixelSpan(), width, height, bitmap.RowBytes, false, cancellationToken);
        }

        var stride = checked(width * 4);
        var byteCount = checked(stride * height);
        var wpfBitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            bitmap.GetPixels(),
            byteCount,
            bitmap.RowBytes);
        wpfBitmap.Freeze();
        return WrapFrozenBitmap(wpfBitmap, width, height);
    }

    private static RenderedPage WrapFrozenBitmap(BitmapSource frozenBitmap, int width, int height)
    {
        var stride = checked(width * 4);
        return RenderedPage.FromNative(
            width,
            height,
            stride,
            frozenBitmap,
            () => ExtractBgraPixels(frozenBitmap, width, height, stride));
    }

    private static byte[] ExtractBgraPixels(BitmapSource source, int width, int height, int stride)
    {
        var converted = source;
        if (converted.Format != PixelFormats.Bgra32)
        {
            converted = new FormatConvertedBitmap(converted, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
        }

        var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
