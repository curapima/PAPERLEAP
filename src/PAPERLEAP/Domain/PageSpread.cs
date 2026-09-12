namespace PAPERLEAP.Domain;

public sealed record PageSpread(int AnchorPage, IReadOnlyList<int> VisualPages);
