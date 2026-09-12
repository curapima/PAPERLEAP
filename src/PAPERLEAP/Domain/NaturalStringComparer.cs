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

        // The span overload avoids allocating two file-name substrings for every
        // comparison. Directory sorting invokes this method O(n log n) times.
        var left = Path.GetFileName(x.AsSpan());
        var right = Path.GetFileName(y.AsSpan());
        var leftIndex = 0;
        var rightIndex = 0;
        while (leftIndex < left.Length && rightIndex < right.Length)
        {
            if (char.IsDigit(left[leftIndex]) && char.IsDigit(right[rightIndex]))
            {
                var leftStart = leftIndex;
                var rightStart = rightIndex;
                while (leftIndex < left.Length && char.IsDigit(left[leftIndex])) leftIndex++;
                while (rightIndex < right.Length && char.IsDigit(right[rightIndex])) rightIndex++;

                var leftNumber = left[leftStart..leftIndex].TrimStart('0');
                var rightNumber = right[rightStart..rightIndex].TrimStart('0');
                var lengthComparison = leftNumber.Length.CompareTo(rightNumber.Length);
                if (lengthComparison != 0) return lengthComparison;
                var numberComparison = leftNumber.CompareTo(rightNumber, StringComparison.Ordinal);
                if (numberComparison != 0) return numberComparison;
            }
            else
            {
                var characterComparison = char.ToUpperInvariant(left[leftIndex])
                    .CompareTo(char.ToUpperInvariant(right[rightIndex]));
                if (characterComparison != 0) return characterComparison;
                leftIndex++;
                rightIndex++;
            }
        }

        return left.Length.CompareTo(right.Length);
    }
}
