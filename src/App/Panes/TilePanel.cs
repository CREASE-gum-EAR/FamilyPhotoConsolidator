using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace PhotoConsolidator.App;

/// <summary>Wrapping grid of equal tiles that only creates the visible ones, so folders with thousands of photos stay quick.</summary>
public sealed class TilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileProperty = DependencyProperty.Register(nameof(Tile), typeof(double), typeof(TilePanel),
        new FrameworkPropertyMetadata(150.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double Tile { get => (double)GetValue(TileProperty); set => SetValue(TileProperty, value); }

    double TileH => Tile + 34;
    Size _view;
    double _offset, _extent;

    int Columns(double width) => Math.Max(1, (int)(width / Tile));
    int Total => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;

    protected override Size MeasureOverride(Size available)
    {
        var _ = InternalChildren; // the generator is only ready after this
        var gen = ItemContainerGenerator;
        double width = double.IsInfinity(available.Width) ? 800 : available.Width, height = double.IsInfinity(available.Height) ? 600 : available.Height;
        int cols = Columns(width), total = Total;
        _extent = Math.Ceiling(total / (double)cols) * TileH;
        _view = new(width, height);
        _offset = Math.Clamp(_offset, 0, Math.Max(0, _extent - height));
        ScrollOwner?.InvalidateScrollInfo();

        int first = Math.Max(0, (int)(_offset / TileH) * cols), last = Math.Min(total - 1, ((int)((_offset + height) / TileH) + 1) * cols - 1);
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            int index = gen.IndexFromGeneratorPosition(pos);
            if (index < first || index > last) { gen.Remove(pos, 1); RemoveInternalChildRange(i, 1); }
        }
        if (last >= first && total > 0)
        {
            var start = gen.GeneratorPositionFromIndex(first);
            int child = start.Offset == 0 ? start.Index : start.Index + 1;
            using (gen.StartAt(start, GeneratorDirection.Forward, true))
                for (int i = first; i <= last; i++, child++)
                {
                    var c = (UIElement)gen.GenerateNext(out var isNew);
                    if (isNew)
                    {
                        if (child >= InternalChildren.Count) AddInternalChild(c); else InsertInternalChild(child, c);
                        gen.PrepareItemContainer(c);
                    }
                    c.Measure(new(Tile, TileH));
                }
        }
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        int cols = Columns(final.Width);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new(i, 0));
            if (index >= 0) InternalChildren[i].Arrange(new(index % cols * Tile, index / cols * TileH - _offset, Tile, TileH));
        }
        return final;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Reset) _offset = 0;
        if (args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove or System.Collections.Specialized.NotifyCollectionChangedAction.Replace or System.Collections.Specialized.NotifyCollectionChangedAction.Move && args.ItemUICount > 0)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        double top = index / Columns(_view.Width) * TileH;
        if (top < _offset) SetVerticalOffset(top); else if (top + TileH > _offset + _view.Height) SetVerticalOffset(top + TileH - _view.Height);
        UpdateLayout();
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _view.Width;
    public double ExtentHeight => _extent;
    public double ViewportWidth => _view.Width;
    public double ViewportHeight => _view.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public ScrollViewer? ScrollOwner { get; set; }
    public void LineUp() => SetVerticalOffset(_offset - 40);
    public void LineDown() => SetVerticalOffset(_offset + 40);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offset - _view.Height);
    public void PageDown() => SetVerticalOffset(_offset + _view.Height);
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offset - 120);
    public void MouseWheelDown() => SetVerticalOffset(_offset + 120);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }
    public void SetVerticalOffset(double offset)
    {
        _offset = Math.Clamp(offset, 0, Math.Max(0, _extent - _view.Height));
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
            if (InternalChildren[i] == visual || InternalChildren[i].IsAncestorOf(visual))
            {
                int index = ItemContainerGenerator.IndexFromGeneratorPosition(new(i, 0));
                double top = index / Columns(_view.Width) * TileH;
                if (top < _offset) SetVerticalOffset(top); else if (top + TileH > _offset + _view.Height) SetVerticalOffset(top + TileH - _view.Height);
                break;
            }
        return rectangle;
    }
}
