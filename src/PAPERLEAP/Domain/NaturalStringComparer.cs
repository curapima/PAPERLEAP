using System.Runtime.CompilerServices;

namespace PAPERLEAP.Domain;

/// <summary>Compares file names in the order people expect (2 before 10).</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static NaturalStringComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        var left = SliceFileName(x.AsSpan());
        var right = SliceFileName(y.AsSpan());
        var leftIndex = 0;
        var rightIndex = 0;
        var leftLength = left.Length;
        var rightLength = right.Length;

        while (leftIndex < leftLength && rightIndex < rightLength)
        {
            var lc = left[leftIndex];
            var rc = right[rightIndex];

            if ((uint)(lc - '0') <= 9u && (uint)(rc - '0') <= 9u)
            {
                while (leftIndex < leftLength && left[leftIndex] == '0') leftIndex++;
                while (rightIndex < rightLength && right[rightIndex] == '0') rightIndex++;

                var leftStart = leftIndex;
                var rightStart = rightIndex;
                while (leftIndex < leftLength && (uint)(left[leftIndex] - '0') <= 9u) leftIndex++;
                while (rightIndex < rightLength && (uint)(right[rightIndex] - '0') <= 9u) rightIndex++;

                var leftDigits = leftIndex - leftStart;
                var rightDigits = rightIndex - rightStart;
                if (leftDigits != rightDigits)
                {
                    return leftDigits - rightDigits;
                }

                if (leftDigits > 0)
                {
                    var cmp = left.Slice(leftStart, leftDigits).SequenceCompareTo(right.Slice(rightStart, rightDigits));
                    if (cmp != 0) return cmp;
                }

                continue;
            }

            if (lc == rc)
            {
                leftIndex++;
                rightIndex++;
                continue;
            }

            if ((lc >= 128 && char.IsDigit(lc)) && (rc >= 128 && char.IsDigit(rc)))
            {
                var leftStart = leftIndex;
                var rightStart = rightIndex;
                while (leftIndex < leftLength && char.IsDigit(left[leftIndex])) leftIndex++;
                while (rightIndex < rightLength && char.IsDigit(right[rightIndex])) rightIndex++;

                var leftNumber = left[leftStart..leftIndex].TrimStart('0');
                var rightNumber = right[rightStart..rightIndex].TrimStart('0');
                var lengthComparison = leftNumber.Length.CompareTo(rightNumber.Length);
                if (lengthComparison != 0) return lengthComparison;
                var numberComparison = leftNumber.SequenceCompareTo(rightNumber);
                if (numberComparison != 0) return numberComparison;
                continue;
            }

            var lu = ToUpperFast(lc);
            var ru = ToUpperFast(rc);
            if (lu != ru) return lu - ru;
            leftIndex++;
            rightIndex++;
        }

        return leftLength - rightLength;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> SliceFileName(ReadOnlySpan<char> span)
    {
        var sep = span.LastIndexOfAny('\\', '/', ':');
        return sep < 0 ? span : span[(sep + 1)..];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char ToUpperFast(char c) =>
        c < 128
            ? (uint)(c - 'a') <= ('z' - 'a') ? (char)(c - 32) : c
            : char.ToUpperInvariant(c);
}
