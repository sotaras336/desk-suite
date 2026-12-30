using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskDrawer;

/// Libraries, the Recycle Bin and the Network inside DeskDrawer: sidebar entries, their pages and the few actions that only make sense there
/// (Restore, Delete forever, Empty the bin). The reading itself is in Places.cs.
public partial class MainWindow
{
    private bool InBin => Places.IsBin(_tab?.Current);

    /// The Libraries page: one card per library, each opening the folder it saves into.
    private void LibraryCards(UIElementCollection c, List<(string, Image, int)> icons)
    {
        PageTitle(c, "Libraries", "Documents, Music, Pictures and Videos");
        c.Add(new Border { Height = 22 });
        var wrap = new FillWrap { MinItemWidth = 250 };
        foreach (var (name, path) in Places.Libraries())
        {
            var card = Card(name, Friendly(path), out var img, 228);
            icons.Add((path, img, 64));
            FolderCardActions(card, path, pinned: _pinned.Contains(path));
            wrap.Children.Add(card);
        }
        c.Add(wrap);
    }

    /// The rows of the Recycle Bin or of a Network place, read on a thread of their own (a network can take many seconds; the window stays alive and says "Loading…").
    private void LoadPlace(string path, CancellationTokenSource cts, Action<List<FileEntry>, string?> done)
    {
        IntPtr owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Task.Run(() =>
        {
            var list = new List<FileEntry>(); string? error = null;
            try
            {
                if (Places.IsBin(path))
                    foreach (var r in Places.BinItems()) list.Add(new FileEntry(r.Key, r.Name, r.IsDir, r.Size, r.Deleted, false) { Origin = r.From });   // "Date modified" shows when it was deleted; the Folder column where it came from
                else
                    foreach (var (name, p, dir) in NetworkRows(path, owner, cts.Token)) list.Add(new FileEntry(p, name, dir, 0, DateTime.MinValue, false));
                list.Sort(Compare);
            }
            catch (Exception ex) { error = ex.Message; }
            if (cts.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() => done(list, error));
        });
    }

    /// A computer that shows nothing may just want a sign-in: Windows' own box asks (only if the computer does), then it is read again.
    private static List<(string Name, string Path, bool IsDir)> NetworkRows(string path, IntPtr owner, CancellationToken cancel)
    {
        bool computer = path != Places.NetTag;
        try { var first = Places.Network(path); if (first.Count > 0 || !computer) return first; }
        catch when (computer) { }
        if (!cancel.IsCancellationRequested)
        {
            using var done = new ManualResetEventSlim();
            SignIn.OnSta(() => { try { SignIn.Connect(owner, path[Places.NetTag.Length..] + @"\IPC$"); } catch { } done.Set(); });
            done.Wait();
        }
        return Places.Network(path);
    }

    /// Right-click in the Recycle Bin or on the Network: only what works there.
    private void PlacesMenu(List<FileEntry>? sel)
    {
        var m = new ContextMenu(); _lastMenu = m; var it = m.Items;
        if (InBin)
        {
            if (sel is { Count: > 0 })
            {
                it.Add(MI("Restore", "\uE777", RestoreSelection, bold: true));
                it.Add(MI("Delete forever", "\uE74D", () => DeleteSelection(true), "Del"));
                it.Add(new Separator());
            }
            it.Add(MI("Empty Recycle Bin", "", EmptyBin, enabled: _tab.Entries is { Count: > 0 }));
            it.Add(MI("Refresh", "", ReloadActive, "F5"));
        }
        else
        {
            if (sel is { Count: > 0 })
            {
                it.Add(MI("Open", "", OpenSelected, "Enter", bold: true));
                it.Add(MI("Open in new tab", "", () => { foreach (var d in sel) AddTab(d.FullPath); }));
                it.Add(new Separator());
            }
            it.Add(MI("Refresh", "", ReloadActive, "F5"));
        }
        it.Add(new Separator()); it.Add(MI("Properties", "", ShowProperties, "Alt+Enter"));
        m.PlacementTarget = List; m.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint; m.IsOpen = true;
    }

    /// Back to where each item came from.
    private void RestoreSelection()
    {
        var sel = Sel(); if (!InBin || sel.Count == 0) return;
        var keys = sel.Select(x => x.FullPath).ToList(); string what = sel.Count == 1 ? "“" + sel[0].Name + "”" : $"{sel.Count:N0} items";
        RunOp(() =>
        {
            int n = Places.Restore(keys);
            if (n < keys.Count) ShellOps.LastError = n == 0 ? "Nothing was restored" : $"Restored {n:N0} of {keys.Count:N0}. The others are still in the Recycle Bin";
            return n == keys.Count;
        }, null, null, () => Flash("Restored " + what));
    }

    private void EmptyBin()
    {
        var h = Hwnd;
        RunOp(() => { bool ok = Places.Empty(h); if (!ok && !_closeWhenIdle) ShellOps.LastError ??= "The Recycle Bin was not emptied"; return ok; }, null, null, () => Flash("The Recycle Bin is empty"));
    }

    /// The sidebar's top-level entries that can be unpinned, by tag, and the names typed in the address bar for them.
    internal static readonly (string Tag, string Name)[] SidebarEntries =
    {
        (HomeTag, "Home"), (RecentTag, "Recent"), (QuickTag, "Quick access"), (Places.LibrariesTag, "Libraries"), (ThisPcTag, "This PC"), (Places.NetTag, "Network"), (Places.BinTag, "Recycle Bin"),
    };

    /// Shows or hides the top-level entries as saved; a hidden node is only collapsed, so nothing is rebuilt or reloaded.
    private void ApplySidebar()
    {
        foreach (TreeViewItem t in Tree.Items) if (t.Tag is string tag) t.Visibility = _settings.HiddenSidebar.Contains(tag) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetSidebar(string tag, bool show)
    {
        _settings.HiddenSidebar.RemoveAll(x => x == tag); if (!show) _settings.HiddenSidebar.Add(tag);
        _settings.Save(); foreach (var w in Application.Current.Windows.OfType<MainWindow>()) w.ApplySidebar();   // every open window follows
    }

    /// "Show Libraries" ... toggles and "Restore default sidebar".
    internal void AddSidebarItems(ItemCollection items, string? unused)
    {
        var sub = MI("Sidebar", "", () => { }); MenuItem? restore = null;
        foreach (var (tag, name) in SidebarEntries)
        {
            var t = tag; MenuItem? row = null;
            row = MI("Show " + name, !_settings.HiddenSidebar.Contains(t) ? Check : "", () =>
            {
                bool show = _settings.HiddenSidebar.Contains(t); SetSidebar(t, show);   // read now, not when the menu was built: a second click must undo the first
                ((TextBlock)row!.Icon).Text = show ? Check : ""; restore!.IsEnabled = _settings.HiddenSidebar.Count > 0 || _settings.SidebarOrder.Count > 0;
            });
            row.StaysOpenOnClick = true;   // several can be switched in a row; Esc or a click outside closes the menu
            sub.Items.Add(row);
        }
        sub.Items.Add(new Separator());
        restore = MI("Restore default sidebar", "", () => { _settings.HiddenSidebar.Clear(); _settings.SidebarOrder.Clear(); _settings.Save(); foreach (var w in Application.Current.Windows.OfType<MainWindow>()) { w.RestoreTopDefault(); w.ApplySidebar(); } }, enabled: _settings.HiddenSidebar.Count > 0 || _settings.SidebarOrder.Count > 0);
        sub.Items.Add(restore);
        items.Add(sub);
    }

    /// Typed in the address bar: "this pc", "recycle bin"... reach an entry that is unpinned.
    internal static string? SidebarAlias(string typed) { string t = typed.Trim().Trim('"'); foreach (var (tag, name) in SidebarEntries) if (string.Equals(t, name, StringComparison.OrdinalIgnoreCase)) return tag; return null; }

    /// The sidebar: Libraries between Quick access and This PC; the Network and the Recycle Bin below it.
    private void BuildPlacesTree()
    {
        var libs = Node("Libraries", Places.LibrariesTag, "\uE8F1", false);
        foreach (var (name, path) in Places.Libraries()) { var n = Node(name, path, "", lazy: true); libs.Items.Add(n); ExactIcon(n); }
        Tree.Items.Insert(Tree.Items.IndexOf(_pc!), libs);
        Tree.Items.Add(Node("Network", Places.NetTag, "\uE839", false));
        Tree.Items.Add(Node("Recycle Bin", Places.BinTag, "\uE74D", false));
        _topDefault = Tree.Items.OfType<TreeViewItem>().Select(n => (string)n.Tag).ToList(); ApplyTopOrder(); ApplySidebar();
    }
}
