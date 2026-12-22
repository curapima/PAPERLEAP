using System.IO;
using BitMiracle.LibTiff.Classic;
using Paperleap.Mobile;

namespace PAPERLEAP.Tests;

public sealed class AndroidImageTests
{
    [Fact]
    public void Tiff_UsesTopLeftOrientationWithRedAndBlueInAndroidOrder()
    {
        using var bytes = new MemoryStream();
        using (var writer = Tiff.ClientOpen("test", "w", bytes, new TiffStream()))
        {
            writer.SetField(TiffTag.IMAGEWIDTH, 2);
            writer.SetField(TiffTag.IMAGELENGTH, 2);
            writer.SetField(TiffTag.SAMPLESPERPIXEL, 3);
            writer.SetField(TiffTag.BITSPERSAMPLE, 8);
            writer.SetField(TiffTag.ROWSPERSTRIP, 2);
            writer.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
            writer.SetField(TiffTag.COMPRESSION, Compression.LZW);
            writer.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB);
            Assert.True(writer.WriteScanline([255, 0, 0, 0, 255, 0], 0));
            Assert.True(writer.WriteScanline([0, 0, 255, 0, 0, 0], 1));
        }
        using var input = new MemoryStream(bytes.ToArray());
        var decoded = TiffPage.Read(input, 500, 500);
        Assert.Equal([0xffff0000u, 0xff00ff00u, 0xff0000ffu, 0xff000000u],
            decoded.Pixels.Select(x => (uint)x).ToArray());
    }

    [Fact]
    public void ModelInput_ReflectsEvenAtSinglePixelBoundaries()
    {
        var input = new byte[Luminance.Input * Luminance.Input];
        Luminance.Fill([1, 2, 3], 3, 1, 0, 0, input);
        int origin = Luminance.Border * Luminance.Input + Luminance.Border;
        Assert.Equal(new byte[] { 3, 2, 1, 2, 3, 2, 1 }, input[(origin - 2)..(origin + 5)]);
        Assert.Equal(input[origin + 1], input[origin + Luminance.Input + 1]);
    }

    [Fact]
    public void Monochrome_SkipsColourAndAlpha_WhileHdPreservesHue()
    {
        int red = unchecked((int)0xffff0000);
        Assert.Null(Luminance.Extract([red], true, default));
        Assert.Null(Luminance.Extract([0], true, default));
        Assert.NotNull(Luminance.Extract([red], false, default));
        int rgb = unchecked((int)0xff345672);
        Assert.Equal(rgb + 0x0a0a0a, Luminance.Adjust(rgb, 138, true));
        Assert.Equal(0x11554433, Luminance.Adjust(0x11554433, 200, true));
    }

    [Fact]
    public void Sharpen_KeepsFlatAreasAndIncreasesInkContrast()
    {
        var pixels = Enumerable.Repeat(unchecked((int)0xffeeeeee), 25).ToArray();
        pixels[12] = unchecked((int)0xff555555);
        var gray = Luminance.Extract(pixels, true, default)!;
        Luminance.Sharpen(pixels, gray, 5, 5, default);
        Assert.True((pixels[12] & 255) < 85);
        Assert.Equal(238, pixels[6] & 255);
    }
}
