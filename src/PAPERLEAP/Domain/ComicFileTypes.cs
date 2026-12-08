using System.Runtime.CompilerServices;

namespace PAPERLEAP.Domain;

public static class ComicFileTypes
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsPdf(string path)
    {
        var len = path.Length;
        return len >= 4
               && path[len - 4] == '.'
               && (path[len - 3] | 0x20) == 'p'
               && (path[len - 2] | 0x20) == 'd'
               && (path[len - 1] | 0x20) == 'f';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsImage(string path)
    {
        var len = path.Length;
        if (len < 4) return false;
        if (path[len - 4] == '.')
        {
            var c1 = path[len - 3] | 0x20;
            var c2 = path[len - 2] | 0x20;
            var c3 = path[len - 1] | 0x20;
            return (c1 == 'j' && c2 == 'p' && c3 == 'g')
                   || (c1 == 'p' && c2 == 'n' && c3 == 'g')
                   || (c1 == 'b' && c2 == 'm' && c3 == 'p')
                   || (c1 == 'g' && c2 == 'i' && c3 == 'f')
                   || (c1 == 't' && c2 == 'i' && c3 == 'f');
        }

        if (len >= 5 && path[len - 5] == '.')
        {
            var c1 = path[len - 4] | 0x20;
            var c2 = path[len - 3] | 0x20;
            var c3 = path[len - 2] | 0x20;
            var c4 = path[len - 1] | 0x20;
            return (c1 == 'j' && c2 == 'p' && c3 == 'e' && c4 == 'g')
                   || (c1 == 't' && c2 == 'i' && c3 == 'f' && c4 == 'f');
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsArchive(string path)
    {
        var len = path.Length;
        if (len < 3) return false;
        if (path[len - 3] == '.')
        {
            return path[len - 2] == '7' && (path[len - 1] | 0x20) == 'z';
        }

        if (len >= 4 && path[len - 4] == '.')
        {
            var c1 = path[len - 3] | 0x20;
            var c2 = path[len - 2] | 0x20;
            var c3 = path[len - 1] | 0x20;
            return (c1 == 'z' && c2 == 'i' && c3 == 'p')
                   || (c1 == 'c' && c2 == 'b' && c3 == 'z');
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSevenZip(string path)
    {
        var len = path.Length;
        return len >= 3
               && path[len - 3] == '.'
               && path[len - 2] == '7'
               && (path[len - 1] | 0x20) == 'z';
    }

    public static bool IsSupportedBookFile(string path) =>
        IsPdf(path) || IsImage(path) || IsArchive(path);

    public static string GetTypeLabel(string path)
    {
        if (IsPdf(path)) return "PDF 漫画";
        if (IsArchive(path)) return IsSevenZip(path) ? "7Z 漫画" : "ZIP/CBZ 漫画";
        if (IsImage(path)) return "图片漫画";
        return "漫画";
    }
}
