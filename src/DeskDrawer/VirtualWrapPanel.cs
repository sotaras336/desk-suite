using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DeskDrawer;

/// The icon and tile views: equal cells in rows that wrap, but only the rows on screen (plus two either side) get a picture slot.
/// The plain WrapPanel built a slot for every file: a 3,783-file folder froze the window for up to 100 s on the first switch to icons and 1-54 s on each zoom step.
/// Inside a group (no scroll viewer of its own) it shows everything, as before.
public sealed class VirtualWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(nameof(ItemWidth), typeof(double), typeof(VirtualWrapPanel), new FrameworkPropertyMetadata(120.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualWrapPanel), new FrameworkPropertyMetadata(120.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

    public static readonly DependencyProperty VerticalProperty = DependencyProperty.Register(nameof(Vertical), typeof(bool), typeof(VirtualWrapPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    /// false: rows, scrolling up and down (icons, tiles). true: columns filled top to bottom, scrolling sideways (the List view).
    public bool Vertical { get => (bool)GetValue(VerticalProperty); set => SetValue(VerticalProperty, value); }

    private const double Pad = 6, Spare = 2;   // the gap before the first line and item; lines kept ready either side of the screen
    private Size _extent, _viewport; private double _off;   // _off: the scroll offset along the scrolling axis
    private int _perLine = 1;
    /// The items that have a slot right now (what is on screen plus the spare lines): what the thumbnails are fetched for.
    public int FirstIndex { get; private set; } = 0; public int LastIndex { get; private set; } = -1;

    // Under a group heading the generator holds only that group's files. (The list's own count is all of them: GenerateNext ran out, returned null,
    // and the view broke or DeskDrawer closed.)
    private int Count => (ItemContainerGenerator as ItemContainerGenerator)?.Items.Count ?? 0;
    private double ItemMain => Math.Max(1, Vertical ? ItemWidth : ItemHeight);   // size of a line along the scrolling axis
    private double ItemCross => Math.Max(1, Vertical ? ItemHeight : ItemWidth);

    protected override Size MeasureOverride(Size avail)
    {
        _ = InternalChildren;   // makes the generator exist
        var gen = ItemContainerGenerator; int n = Count; bool v = Vertical;
        double main = ItemMain, cross = ItemCross, availMain = v ? avail.Width : avail.Height, availCross = v ? avail.Height : avail.Width;
        if (double.IsInfinity(availCross)) availCross = cross * 4 + Pad;
        _perLine = Math.Max(1, (int)((availCross - Pad) / cross));
        int lines = (n + _perLine - 1) / _perLine; double total = lines == 0 ? 0 : Pad + lines * main;
        bool scrolls = ScrollOwner != null && !double.IsInfinity(availMain);
        double view = scrolls ? availMain : total;
        _off = Math.Clamp(_off, 0, Math.Max(0, total - view));
        int first = 0, last = n - 1;
        if (scrolls && n > 0)
        {
            int l0 = Math.Max(0, (int)Math.Floor((_off - Pad) / main) - (int)Spare), l1 = Math.Min(lines - 1, (int)Math.Ceiling((_off + view - Pad) / main) + (int)Spare);
            first = l0 * _perLine; last = Math.Min(n - 1, (l1 + 1) * _perLine - 1);
        }
        // let go of what has left the range, then build what has entered it
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            int idx = gen.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (idx < first || idx > last) { gen.Remove(new GeneratorPosition(i, 0), 1); RemoveInternalChildRange(i, 1); }
        }
        if (n > 0)
        {
            var pos = gen.GeneratorPositionFromIndex(first); int at = pos.Offset == 0 ? pos.Index : pos.Index + 1;
            using (gen.StartAt(pos, GeneratorDirection.Forward, true))
                for (int i = first; i <= last; i++, at++)
                {
                    var child = (UIElement)gen.GenerateNext(out bool isNew);
                    if (isNew) { if (at >= InternalChildren.Count) AddInternalChild(child); else InsertInternalChild(at, child); gen.PrepareItemContainer(child); }
                    child.Measure(new Size(Math.Max(1, ItemWidth), Math.Max(1, ItemHeight)));
                }
        }
        FirstIndex = first; LastIndex = last;
        var ext = v ? new Size(total, availCross) : new Size(availCross, total); var vp = v ? new Size(view, availCross) : new Size(availCross, view);
        if (ext != _extent || vp != _viewport) { _extent = ext; _viewport = vp; ScrollOwner?.InvalidateScrollInfo(); }
        return vp;
    }

    protected override Size ArrangeOverride(Size final)
    {
        double w = Math.Max(1, ItemWidth), h = Math.Max(1, ItemHeight);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int idx = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            double m = Pad + idx / _perLine * ItemMain - _off, c = Pad + idx % _perLine * ItemCross;
            InternalChildren[i].Arrange(Vertical ? new Rect(m, c, w, h) : new Rect(c, m, w, h));
        }
        return final;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace: RemoveInternalChildRange(args.Position.Index, args.ItemUICount); break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move: RemoveInternalChildRange(args.OldPosition.Index, args.ItemUICount); break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset: RemoveInternalChildRange(0, InternalChildren.Count); break;
        }
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= Count) return;
        if (ScrollOwner == null) { (index < InternalChildren.Count ? InternalChildren[index] as FrameworkElement : null)?.BringIntoView(); return; }   // under a heading the list scrolls, not this panel
        double top = Pad + index / _perLine * ItemMain, bottom = top + ItemMain, view = Vertical ? _viewport.Width : _viewport.Height;
        if (top < _off) SetOffset(top - Pad); else if (bottom > _off + view) SetOffset(bottom - view);
    }

    private void SetOffset(double offset)
    {
        double view = Vertical ? _viewport.Width : _viewport.Height, total = Vertical ? _extent.Width : _extent.Height;
        offset = Math.Clamp(offset, 0, Math.Max(0, total - view)); if (offset != _off) { _off = offset; InvalidateMeasure(); ScrollOwner?.InvalidateScrollInfo(); }
    }

    // ---- IScrollInfo (one axis, in pixels) ----
    public bool CanVerticallyScroll { get => !Vertical; set { } }
    public bool CanHorizontallyScroll { get => Vertical; set { } }
    public double ExtentWidth => _extent.Width; public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width; public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => Vertical ? _off : 0; public double VerticalOffset => Vertical ? 0 : _off;
    public ScrollViewer? ScrollOwner { get; set; }
    public void SetVerticalOffset(double offset) { if (!Vertical) SetOffset(offset); }
    public void SetHorizontalOffset(double offset) { if (Vertical) SetOffset(offset); }
    public void LineUp() { if (!Vertical) SetOffset(_off - 48); } public void LineDown() { if (!Vertical) SetOffset(_off + 48); }
    public void LineLeft() { if (Vertical) SetOffset(_off - 48); } public void LineRight() { if (Vertical) SetOffset(_off + 48); }
    public void PageUp() { if (!Vertical) SetOffset(_off - _viewport.Height); } public void PageDown() { if (!Vertical) SetOffset(_off + _viewport.Height); }
    public void PageLeft() { if (Vertical) SetOffset(_off - _viewport.Width); } public void PageRight() { if (Vertical) SetOffset(_off + _viewport.Width); }
    public void MouseWheelUp() => LineUp(); public void MouseWheelDown() => LineDown();
    public void MouseWheelLeft() => LineLeft(); public void MouseWheelRight() => LineRight();
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (var d = visual; d != null && d != this; d = VisualTreeHelper.GetParent(d) as Visual)
            if (VisualTreeHelper.GetParent(d) == this && d is UIElement c)
            {
                int idx = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(InternalChildren.IndexOf(c), 0)); if (idx >= 0) BringIndexIntoView(idx);
                break;
            }
        return rectangle;
    }
}
