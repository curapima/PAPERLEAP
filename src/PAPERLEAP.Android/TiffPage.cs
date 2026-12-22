using System.IO;
using BitMiracle.LibTiff.Classic;

namespace Paperleap.Mobile;

internal sealed record TiffPage(int[] Pixels, int Width, int Height)
{
    public static TiffPage Read(Stream input, int width, int height)
    {
        using var tiff = Tiff.ClientOpen("page", "r", input, new TiffStream()) ??
            throw new InvalidDataException("无法读取 TIFF。");
        int w = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        int h = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        // LibTiff's RGBA reader allocates a full raster before sampling.
        if (w <= 0 || h <= 0 || (long)w * h > 12_000_000 || Math.Max(w, h) > 65_536)
            throw new InvalidDataException("TIFF 原图尺寸超过限制。");
        var data = new int[w * h];
        if (!tiff.ReadRGBAImageOriented(w, h, data, BitMiracle.LibTiff.Classic.Orientation.TOPLEFT))
            throw new InvalidDataException("TIFF 数据损坏。");
        int step = PageLimits.SampleSize(w, h, width, height);
        int cols = (w - 1) / step + 1, rows = (h - 1) / step + 1;
        var result = step == 1 ? data : new int[cols * rows];
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < cols; x++)
        {
            int abgr = data[(y * w + x) * step];
            result[y * cols + x] = (abgr & unchecked((int)0xff00ff00)) | ((abgr & 255) << 16) | ((abgr >> 16) & 255);
        }
        return new(result, cols, rows);
    }
}
