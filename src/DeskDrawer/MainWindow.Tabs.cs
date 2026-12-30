using System.IO;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskDrawer;

/// Tab extras: right-click menu (duplicate, close others / to the right, reopen closed), Ctrl+Shift+T, and dragging a tab sideways to reorder.
public partial class MainWindow
{
    private readonly Stack<string> _closed = new();
    private TabState? _dragTab;

    private void ReopenClosed()
    {
        while (_closed.Count > 0) { var p = _closed.Pop(); if (IsVirtual(p) || Reach.Dir(p)) { NewTab(p); return; } }   // skip folders deleted since
        Flash("No closed tabs to reopen");
    }

    private void Tab_RightUp(object s, MouseButtonEventArgs e)
    {
        if (TabOf(s) is not { } t) return;
        int i = _tabs.IndexOf(t);
        var m = new ContextMenu();
        m.Items.Add(MI("New tab", "", () => NewTab(t.Current), "Ctrl+T"));
        m.Items.Add(MI("Duplicate tab", "", () => { if (t.Current != null) { AddTab(t.Current); _tabs.Move(_tabs.Count - 1, _tabs.IndexOf(t) + 1); Activate(_tabs[_tabs.IndexOf(t) + 1]); } }));
        m.Items.Add(MI("Open in new window", "", () => { Activate(t); OpenNewWindow(); }, "Ctrl+N"));
        if (SplitOn && (t == _partner || t == _tab)) { m.Items.Add(MI("Close split view", "", () => SetSplit(false), "Ctrl+\\")); m.Items.Add(MI("Swap sides", "", SwapSides)); }
        else if (t == _tab) m.Items.Add(MI("Split view", "", () => SetSplit(true), "Ctrl+\\"));
        else m.Items.Add(MI("Show on the other side", "", () => SetSplit(true, t)));   // split view with this tab next to the one you are in
        m.Items.Add(MI("Side by side in two windows", "", () => { Activate(t); SideBySide(); }, "Ctrl+Shift+S"));
        m.Items.Add(new Separator());
        m.Items.Add(MI("Close tab", "", () => CloseTab(t), "Ctrl+W"));
        m.Items.Add(MI("Close other tabs", "", () => { foreach (var o in _tabs.Where(x => x != t).ToList()) CloseTab(o); }, enabled: _tabs.Count > 1));
        m.Items.Add(MI("Close tabs to the right", "", () => { foreach (var o in _tabs.Skip(_tabs.IndexOf(t) + 1).ToList()) CloseTab(o); }, enabled: i < _tabs.Count - 1));
        m.Items.Add(new Separator());
        m.Items.Add(MI("Reopen closed tab", "", ReopenClosed, "Ctrl+Shift+T", enabled: _closed.Count > 0));
        m.IsOpen = true; e.Handled = true;
    }

    /// Right-click on the sidebar: the same useful things as on a folder in the list, plus pin / unpin.
    private void Tree_RightUp(object s, MouseButtonEventArgs e)
    {
        _menuScreen = PointToScreen(e.GetPosition(this));
        if (TreeItemOf(e.OriginalSource) is not { Tag: string path } top || path == Placeholder) { var bm = new ContextMenu(); AddSidebarItems(bm.Items, null); bm.IsOpen = true; e.Handled = true; return; }   // empty space: which entries show
        var m = new ContextMenu();
        if (Tree.Items.Contains(top)) { m.Items.Add(MI("Unpin from sidebar", "", () => SetSidebar(path, false))); m.Items.Add(new Separator()); }
        m.Items.Add(MI("Open", "", () => Navigate(path), bold: true));
        m.Items.Add(MI("Open in new tab", "", () => NewTab(path)));
        m.Items.Add(MI("Open in new window", "", () => OpenNewWindow(path)));
        if (_pick == null) m.Items.Add(MI("Open on the other side", "", () => OpenOnOtherSide(path)));   // split view
        if (!IsVirtual(path))
        {
            bool pinned = _pinned.Contains(path);
            m.Items.Add(new Separator());
            m.Items.Add(MI(pinned ? "Unpin from Home" : "Pin to Home", "", () => TogglePin(path, !pinned)));
            m.Items.Add(MI("Open in Terminal", "", () => OpenTerminal(path)));
            m.Items.Add(MI("Copy as path", "", () => { try { System.Windows.Clipboard.SetText("\"" + path + "\""); } catch { } }));
            if (Eject.Can(path)) { m.Items.Add(MI("Eject", "\uF847", () => EjectDrive(path))); if (CardSlots.IsRemovable(path)) CardSlots.Check(path); }   // the card may have left unsaid
            AddUsageItem(m.Items, path);
            m.Items.Add(MI("Properties", "", () => PropertiesOf(path)));
            m.Items.Add(new Separator());
            m.Items.Add(MoreMenu(new List<string> { path }, true));
        }
        m.Items.Add(new Separator()); AddSidebarItems(m.Items, null);
        m.IsOpen = true; e.Handled = true;
    }

    /// Every window lets go of the drive first (its folder watchers would keep it busy), then Windows is asked to remove it.
    private async void EjectDrive(string root)
    {
        string name = root.TrimEnd('\\');
        var roots = Eject.SameDisk(root);
        foreach (var w in System.Windows.Application.Current.Windows.OfType<MainWindow>().ToList()) w.LeaveDrives(roots);
        foreach (var r in roots) PropertiesWindow.StopUnder(r);   // a Properties window may still be counting a folder on it
        Flash("Ejecting " + name + "…");
        string? error = await Task.Run(() => Eject.Run(root));
        if (error == null) Flash("It's safe to unplug " + name);
        else JobWindow.Warn(this, error);
    }

    private void LeaveDrives(List<string> roots)
    {
        bool On(string? p) => p != null && roots.Any(r => (IsSearch(p) ? SearchParts(p).Root : IsUsage(p) ? UsageDir(p) : p).StartsWith(r, StringComparison.OrdinalIgnoreCase));
        foreach (var t in _tabs.ToList()) if (On(t.Current)) NavigateTab(t, ThisPcTag, push: false);
        foreach (var r in roots) StopWatchingForRemoval(r);   // that handle alone would keep a card from being locked
        ResetWatcher(); ResetPeerWatcher();
    }

    /// Holding a tab and sliding over its neighbour swaps them, like a browser.
    private void Tab_Move(object s, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _dragTab = null; return; }
        if (_dragTab == null || TabOf(s) is not { } over || over == _dragTab) return;
        int from = _tabs.IndexOf(_dragTab), to = _tabs.IndexOf(over);
        if (from >= 0 && to >= 0) _tabs.Move(from, to);
    }
}
