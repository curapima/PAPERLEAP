namespace ComicAgain.Rendering;

public sealed record RenderedPage(int Width, int Height, int Stride, byte[] Pixels)
{
    public long SizeBytes => Pixels.LongLength;
}
