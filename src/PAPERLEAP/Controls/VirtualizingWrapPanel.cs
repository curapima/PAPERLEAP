using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace PAPERLEAP.Controls;

/// <summary>
/// Pixel-accurate virtualizing wrap panel implementing IScrollInfo. Only materializes item
/// containers intersecting the visible viewport (plus a small buffer), allowing folders and
/// online catalogs with thousands of comics to open and scroll instantaneously.
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(220d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(356d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private const int BufferRows = 2;
    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _itemsPerRow = 1;
    private int _firstRealizedIndex;
    private int _lastRealizedIndex = -1;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var itemCount = itemsControl?.Items.Count ?? 0;
        var itemWidth = Math.Max(1, ItemWidth);
        var itemHeight = Math.Max(1, ItemHeight);

        var viewportWidth = double.IsInfinity(availableSize.Width)
            ? Math.Max(itemWidth, _viewport.Width > 0 ? _viewport.Width : itemWidth * 4)
            : Math.Max(1, availableSize.Width);
        var itemsPerRow = Math.Max(1, (int)Math.Floor(viewportWidth / itemWidth));
        _itemsPerRow = itemsPerRow;

        var totalRows = itemCount == 0 ? 0 : (itemCount + itemsPerRow - 1) / itemsPerRow;
        var extentHeight = totalRows * itemHeight;
        var extentWidth = Math.Min(viewportWidth, Math.Min(itemCount, itemsPerRow) * itemWidth);
        var viewportHeight = double.IsInfinity(availableSize.Height) ? extentHeight : availableSize.Height;

        UpdateScrollInfo(new Size(viewportWidth, viewportHeight), new Size(extentWidth, extentHeight));

        // Access InternalChildren before ItemContainerGenerator so WPF attaches the generator.
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null || itemCount == 0)
        {
            RemoveAllChildren(children);
            _firstRealizedIndex = 0;
            _lastRealizedIndex = -1;
            return new Size(
                double.IsInfinity(availableSize.Width) ? extentWidth : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? extentHeight : availableSize.Height);
        }

        var firstVisibleRow = (int)Math.Floor(_offset.Y / itemHeight);
        var lastVisibleRow = (int)Math.Ceiling((_offset.Y + viewportHeight) / itemHeight);
        var firstRow = Math.Max(0, firstVisibleRow - BufferRows);
        var lastRow = Math.Min(totalRows - 1, lastVisibleRow + BufferRows);
        var firstIndex = Math.Min(itemCount - 1, firstRow * itemsPerRow);
        var lastIndex = Math.Min(itemCount - 1, (lastRow + 1) * itemsPerRow - 1);

        _firstRealizedIndex = firstIndex;
        _lastRealizedIndex = lastIndex;

        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
        var childMeasureSize = new Size(itemWidth, itemHeight);

        using (generator.StartAt(startPos, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (var itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
            {
                var child = generator.GenerateNext(out var newlyRealized) as UIElement;
                if (child is null) continue;

                if (newlyRealized)
                {
                    if (childIndex >= children.Count)
                    {
                        AddInternalChild(child);
                    }
                    else
                    {
                        InsertInternalChild(childIndex, child);
                    }

                    generator.PrepareItemContainer(child);
                }

                child.Measure(childMeasureSize);
            }
        }

        CleanUpItems(firstIndex, lastIndex);

        return new Size(
            double.IsInfinity(availableSize.Width) ? extentWidth : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? extentHeight : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        var children = InternalChildren;
        if (generator is null || children.Count == 0)
        {
            return finalSize;
        }

        var itemWidth = Math.Max(1, ItemWidth);
        var itemHeight = Math.Max(1, ItemHeight);
        var itemsPerRow = Math.Max(1, _itemsPerRow);

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0) continue;

            var row = itemIndex / itemsPerRow;
            var col = itemIndex % itemsPerRow;
            var x = col * itemWidth - _offset.X;
            var y = row * itemHeight - _offset.Y;
            child.Arrange(new Rect(x, y, itemWidth, itemHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.OldPosition.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                SetVerticalOffset(0);
                break;
        }

        base.OnItemsChanged(sender, args);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        var itemHeight = Math.Max(1, ItemHeight);
        var row = index / Math.Max(1, _itemsPerRow);
        var top = row * itemHeight;
        var bottom = top + itemHeight;
        if (top < _offset.Y)
        {
            SetVerticalOffset(top);
        }
        else if (bottom > _offset.Y + _viewport.Height)
        {
            SetVerticalOffset(bottom - _viewport.Height);
        }
    }

    private void CleanUpItems(int minDesiredGenerated, int maxDesiredGenerated)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null) return;

        for (var i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(position);
            if (itemIndex < minDesiredGenerated || itemIndex > maxDesiredGenerated)
            {
                generator.Remove(position, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private void RemoveAllChildren(UIElementCollection children)
    {
        if (children.Count == 0) return;
        var generator = ItemContainerGenerator;
        if (generator is not null)
        {
            generator.RemoveAll();
        }

        RemoveInternalChildRange(0, children.Count);
    }

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        var maxOffsetY = Math.Max(0, extent.Height - viewport.Height);
        var clampedY = Math.Clamp(_offset.Y, 0, maxOffsetY);
        var changed = viewport != _viewport || extent != _extent || Math.Abs(clampedY - _offset.Y) > 0.01;
        _viewport = viewport;
        _extent = extent;
        _offset = new Point(0, clampedY);
        if (changed)
        {
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    public void LineUp() => SetVerticalOffset(_offset.Y - 48);
    public void LineDown() => SetVerticalOffset(_offset.Y + 48);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - 120);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + 120);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        var maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        var clamped = double.IsNaN(offset) ? 0 : Math.Clamp(offset, 0, maxOffset);
        if (Math.Abs(clamped - _offset.Y) < 0.01) return;
        _offset = new Point(0, clamped);
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is UIElement element && InternalChildren.Contains(element))
        {
            var childIndex = InternalChildren.IndexOf(element);
            var itemIndex = ItemContainerGenerator?.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0)) ?? -1;
            if (itemIndex >= 0)
            {
                BringIndexIntoView(itemIndex);
            }
        }

        return rectangle;
    }

    public (int FirstIndex, int LastIndex) RealizedRange => (_firstRealizedIndex, _lastRealizedIndex);
}
