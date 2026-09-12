using PAPERLEAP.Domain;

namespace PAPERLEAP.Tests;

public sealed class NaturalStringComparerTests
{
    [Fact]
    public void VolumeNumbers_AreSortedNaturally()
    {
        string[] names = ["第10卷.pdf", "第2卷.pdf", "第1卷.pdf"];

        var sorted = names.OrderBy(name => name, NaturalStringComparer.Instance).ToArray();

        Assert.Equal(["第1卷.pdf", "第2卷.pdf", "第10卷.pdf"], sorted);
    }
}
