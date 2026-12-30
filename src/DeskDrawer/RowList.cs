using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskDrawer;

/// The file list keeps the rows it has built and fills them with the next folder's files: building rows is what made opening a folder slow.
/// (WPF's own recycling only covers scrolling; a new folder is a new list, and it throws every row away.)
public sealed class RowList : ListView
{
    private const int Keep = 120;   // a tall window shows about 30, plus the pages kept ready above and below
    private readonly Stack<ListViewItem> _spare = new();

    protected override DependencyObject GetContainerForItemOverride()
    {
        // Details view only. A row still inside a thrown-away group panel cannot be moved: it is let go.
        while (View != null && _spare.Count > 0) { var row = _spare.Pop(); if (VisualTreeHelper.GetParent(row) == null) return row; }
        return base.GetContainerForItemOverride();
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        base.ClearContainerForItemOverride(element, item);
        // only plain Details rows: an icon or tile row (the folder before may use that view) keeps its own style and template and would show up wrong
        if (View != null && element is ListViewItem row && _spare.Count < Keep && row.ContentTemplate == null && row.ReadLocalValue(StyleProperty) == DependencyProperty.UnsetValue)
        {
            row.Content = item;   // left on its old file: blanking it makes the row throw its cells away
            _spare.Push(row);
        }
    }
}

/// Keeps the columns on a row that is put aside: taking them off (GridView's own way) throws the row's cells away.
public sealed class RowGrid : GridView
{
    protected override void ClearItem(ListViewItem item) { }
}
