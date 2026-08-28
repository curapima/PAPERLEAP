namespace ComicAgain.Domain;

public readonly record struct PageSize(double Width, double Height)
{
    public double AspectRatio => Height <= 0 ? 1 : Width / Height;
}
