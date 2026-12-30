using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskDrawer;

/// Drag the pinned folders under Quick access in the sidebar to put them in the order you want. A thin line shows where one will land; Esc cancels. The order is DeskDrawer's
/// own (Settings.QuickOrder), applied wherever the pins are read, so Home and the Quick access page follow it too. Files dragged onto a pinned folder still copy or move as before.
public partial class MainWindow
{
    private const string QuickFormat = "DeskDrawer.QuickItem";
    private const string TopFormat = "DeskDrawer.SidebarItem";
    private bool _qTop;
    private TreeViewItem? _qItem, _pressed; private Point _qStart; private InsertLine? _qLine; private bool _qMoving;

    private bool IsQuickChild(TreeViewItem it) => _quick != null && ItemsControl.ItemsControlFromItemContainer(it) == _quick && it.Tag is string p && p != Placeholder;

    /// Pressing a pinned folder waits: it is opened on release if you did not drag (selecting on the press would open it at the start of every drag).
    private bool IsTopEntry(TreeViewItem it) => ItemsControl.ItemsControlFromItemContainer(it) == Tree && it.Tag is string;

    /// The pressed pin or entry lights up at once: it only opens on release, and until then nothing showed that the press had been taken.
    private void Press(TreeViewItem? it) { _pressed?.ClearValue(TreePress.DownProperty); _pressed = it; it?.SetValue(TreePress.DownProperty, true); }
    private void Tree_Leave(object s, MouseEventArgs e) => Press(null);

    private bool QuickDown(MouseButtonEventArgs e)
    {
        _qItem = null; Press(null);
        if (OnTreeArrow(e.OriginalSource) || TreeItemOf(e.OriginalSource) is not { } it || !(IsQuickChild(it) || IsTopEntry(it))) return false;
        if (e.ClickCount % 2 == 0 && it.HasItems) { it.IsExpanded = !it.IsExpanded; _treeReclick = null; e.Handled = true; return true; }   // the double-click the tree would have acted on, had we not taken the press
        Press(it); _qTop = IsTopEntry(it); _qItem = it; _qStart = e.GetPosition(Tree); _treeReclick = null; e.Handled = true; return true;
    }

    private bool QuickUp(MouseButtonEventArgs e)
    {
        Press(null); var it = _qItem; _qItem = null; if (it == null) return false;
        if (TreeItemOf(e.OriginalSource) == it && it.Tag is string path)
        {
            it.Focus();
            if (!it.IsSelected) it.IsSelected = true;   // opens it (Tree_Selected)
            else if (!string.Equals(_tab.Current?.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) Navigate(path);
        }
        return true;
    }

    private void Tree_Move(object s, MouseEventArgs e)
    {
        if (_pressed != null && (e.LeftButton != MouseButtonState.Pressed || TreeItemOf(e.OriginalSource) != _pressed)) Press(null);
        if (_qItem is not { } it || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Tree);
        if (Math.Abs(p.X - _qStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - _qStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _qItem = null; Press(null);
        try { DragDrop.DoDragDrop(Tree, new DataObject(_qTop ? TopFormat : QuickFormat, (string)it.Tag), DragDropEffects.Move); }   // Esc cancels, as in any drag
        finally { ShowQuickLine(null, false); }
        e.Handled = true;
    }

    /// A pinned folder being dragged over the sidebar (true = it was one, and is handled here).
    private bool QuickDrag(DragEventArgs e, bool drop)
    {
        bool top = e.Data.GetDataPresent(TopFormat); if (!top && !e.Data.GetDataPresent(QuickFormat)) return false;
        e.Handled = true; e.Effects = DragDropEffects.None;
        var it = TreeItemOf(e.OriginalSource); var group = top ? (ItemsControl)Tree : _quick;   // a pinned folder only lands among pinned folders, a top-level entry only among top-level entries
        while (it != null && ItemsControl.ItemsControlFromItemContainer(it) != group) it = ItemsControl.ItemsControlFromItemContainer(it) as TreeViewItem;   // over an entry's own sub-folders: its row
        if (it == null || !(top ? IsTopEntry(it) : IsQuickChild(it)) || it.Header is not FrameworkElement head || it.Visibility != Visibility.Visible) { ShowQuickLine(null, false); return true; }
        bool after = e.GetPosition(head).Y > head.ActualHeight / 2; e.Effects = DragDropEffects.Move;
        if (!drop) { ShowQuickLine(it, after); return true; }
        ShowQuickLine(null, false);
        if (top) { TopMove((string)e.Data.GetData(TopFormat), (string)it.Tag, after); return true; }
        QuickMove((string)e.Data.GetData(QuickFormat), (string)it.Tag, after);
        return true;
    }

    /// The sidebar order after moving one path to just before or after another.
    internal static List<string> Moved(List<string> cur, string from, string to, bool after)
    {
        var l = cur.ToList(); bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        int f = l.FindIndex(x => Eq(x, from)); if (f < 0 || Eq(from, to)) return l;
        var item = l[f]; l.RemoveAt(f); int t = l.FindIndex(x => Eq(x, to)); if (t < 0) return cur.ToList();
        l.Insert(after ? t + 1 : t, item); return l;
    }

    /// The top-level entries after putting the ones you ordered into the slots they already hold (entries you never moved keep their place).
    internal static List<string> SlotOrder(List<string> cur, List<string> order)
    {
        var res = cur.ToList(); var slots = new List<int>(); var listed = new List<string>();
        for (int i = 0; i < cur.Count; i++) if (order.FindIndex(o => string.Equals(o, cur[i], StringComparison.OrdinalIgnoreCase)) >= 0) { slots.Add(i); listed.Add(cur[i]); }
        listed = listed.OrderBy(t => order.FindIndex(o => string.Equals(o, t, StringComparison.OrdinalIgnoreCase))).ToList();
        for (int k = 0; k < slots.Count; k++) res[slots[k]] = listed[k];
        return res;
    }

    /// Puts the top-level entries in the saved order (only rows that are out of place move, so open ones stay open and selected).
    private void ApplyTopOrder()
    {
        var nodes = Tree.Items.OfType<TreeViewItem>().ToList(); var want = SlotOrder(nodes.Select(n => (string)n.Tag).ToList(), _settings.SidebarOrder);
        _qMoving = true;
        try
        {
            for (int i = 0; i < want.Count; i++)
            {
                if ((string)((TreeViewItem)Tree.Items[i]).Tag == want[i]) continue;
                var n = nodes.First(x => (string)x.Tag == want[i]); bool sel = n.IsSelected; Tree.Items.Remove(n); Tree.Items.Insert(i, n); if (sel) n.IsSelected = true;
            }
        }
        finally { _qMoving = false; }
    }

    private List<string> _topDefault = new();
    /// "Restore default sidebar": the top-level entries go back to the order they were built in.
    private void RestoreTopDefault() { var keep = _settings.SidebarOrder; _settings.SidebarOrder = _topDefault; try { ApplyTopOrder(); } finally { _settings.SidebarOrder = keep; } }

    internal IEnumerable<string> TopTags() => Tree.Items.OfType<TreeViewItem>().Select(n => (string)n.Tag);

    internal void TopMove(string from, string to, bool after)
    {
        var tags = Tree.Items.OfType<TreeViewItem>().Select(n => (string)n.Tag).ToList(); var order = Moved(tags, from, to, after);
        if (order.SequenceEqual(tags)) return;
        _settings.SidebarOrder = order; _settings.Save();
        foreach (var w in Application.Current.Windows.OfType<MainWindow>()) w.ApplyTopOrder();   // every open window follows
    }

    private void QuickMove(string from, string to, bool after)
    {
        if (_quick == null) return;
        var nodes = _quick.Items.OfType<TreeViewItem>().ToList(); var order = Moved(nodes.Select(n => (string)n.Tag).ToList(), from, to, after);
        var node = nodes.FirstOrDefault(n => string.Equals((string)n.Tag, from, StringComparison.OrdinalIgnoreCase)); int at = order.FindIndex(x => string.Equals(x, from, StringComparison.OrdinalIgnoreCase));
        if (node == null || at < 0 || nodes.IndexOf(node) == at) return;
        bool selected = node.IsSelected; _qMoving = true;   // only the one row moves; it stays selected without opening again
        try { _quick.Items.Remove(node); _quick.Items.Insert(at, node); if (selected) node.IsSelected = true; } finally { _qMoving = false; }
        _settings.QuickOrder = order; _settings.Save();
        foreach (var t in _tabs) if (t.Current is HomeTag or QuickTag) LoadTab(t);   // Home's pinned cards follow
    }

    private void ShowQuickLine(TreeViewItem? target, bool after)
    {
        var layer = AdornerLayer.GetAdornerLayer(Tree); if (layer == null) return;
        if (target?.Header is not FrameworkElement head) { if (_qLine != null) { layer.Remove(_qLine); _qLine = null; } return; }
        var top = head.TransformToAncestor(Tree).Transform(new Point(0, after ? head.ActualHeight : 0));
        if (_qLine == null) layer.Add(_qLine = new InsertLine(Tree, (Brush)FindResource("Accent")));
        _qLine.Set(top.X, Tree.ActualWidth - 8, top.Y);
    }

    private sealed class InsertLine : Adorner
    {
        private readonly Pen _pen; private double _x1, _x2, _y;
        public InsertLine(UIElement el, Brush b) : base(el) { IsHitTestVisible = false; _pen = new Pen(b, 2); }
        public void Set(double x1, double x2, double y) { if (_x1 == x1 && _x2 == x2 && _y == y) return; _x1 = x1; _x2 = x2; _y = y; InvalidateVisual(); }
        protected override void OnRender(DrawingContext dc) => dc.DrawLine(_pen, new Point(_x1, _y), new Point(_x2, _y));
    }
}

/// A sidebar row that is being pressed (App.xaml draws it like a selected one).
public static class TreePress
{
    public static readonly DependencyProperty DownProperty = DependencyProperty.RegisterAttached("Down", typeof(bool), typeof(TreePress));
    public static bool GetDown(DependencyObject d) => (bool)d.GetValue(DownProperty);
    public static void SetDown(DependencyObject d, bool value) => d.SetValue(DownProperty, value);
}
