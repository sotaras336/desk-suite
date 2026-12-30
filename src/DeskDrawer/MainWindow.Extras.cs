using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DeskDrawer;

/// Tick boxes for picking files by tapping, Redo, and the details view's column widths.
public partial class MainWindow
{
    // ---------- tick boxes (View > Tick boxes, off by default) ----------

    // List.Tag drives the boxes (style "Tick" in App.xaml): null = none, "some" = under the pointer and on selected items, "all" = on every item
    private bool _tickTouch, _ticking;

    private void InitTicks()
    {
        List.PreviewTouchDown += (_, _) => { _tickTouch = true; UpdateTicks(); };
        List.PreviewStylusDown += (_, _) => { _tickTouch = true; UpdateTicks(); };
        List.PreviewMouseMove += (_, e) => { if (_tickTouch && e.StylusDevice == null) { _tickTouch = false; UpdateTicks(); } };
        List.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) => { if (e.OriginalSource is ToggleButton) { _ticking = true; UpdateTicks(); if (!List.IsKeyboardFocusWithin) List.Focus(); } }));   // Delete, Ctrl+C... then act on what was ticked
        List.SelectionChanged += (_, _) => { if (_ticking && List.SelectedItems.Count == 0) { _ticking = false; UpdateTicks(); } };
        Activated += (_, _) => { UpdateTicks(); UpdateMarks(); };   // switched on or off in another window
        UpdateTicks(); UpdateMarks();
        // OneDrive doesn't always report the end of an upload as a change in the folder: what shows as syncing is asked about again while the window is up
        var again = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        again.Tick += (_, _) => { foreach (var t in new[] { _tab, SplitOn ? _partner : null }) if (t?.Entries?.Where(x => x.Cloud == CloudMark.Syncing).ToList() is { Count: > 0 } s) DeskDrawer.Cloud.Refine(s); };
        IsVisibleChanged += (_, _) => again.IsEnabled = IsVisible;
    }

    // ---------- OneDrive marks (View > OneDrive marks, on by default) ----------

    private void UpdateMarks()
    {
        bool on = _settings.CloudMarks; DeskDrawer.Cloud.Off = !on;
        if ((bool)GetValue(CloudBadge.ShownProperty) == on) return;
        SetValue(CloudBadge.ShownProperty, on);
        if (on) foreach (var t in _tabs) if (t.Entries != null) DeskDrawer.Cloud.Refine(t.Entries);   // rows read while it was off
    }

    private void ToggleCloudMarks()
    {
        _settings.CloudMarks = !_settings.CloudMarks; _settings.Save();
        foreach (var w in Application.Current.Windows.OfType<MainWindow>()) w.UpdateMarks();   // every open window, not only this one
        Flash(_settings.CloudMarks ? "OneDrive marks on" : "OneDrive marks off");
    }

    private void UpdateTicks()
    {
        // A Save or folder picker takes one item: no boxes and no room for them. An Open that turns out to take one file keeps the room (nothing moves) and shows none.
        bool room = _settings.TickBoxes && (_pick == null || !(_pickSave || _pickFolder)), on = room && (_pick == null || _pickMany);
        double w = room ? 26.0 : 0.0;
        if ((double)Resources["TickW"] != w) { Resources["TickW"] = w; Resources["ListNameW"] = room ? 190.0 : 216.0; }   // only on a change: this runs on every finger touch
        string? tag = !on ? null : _tickTouch || _ticking ? "all" : "some";
        if ((string?)List.Tag != tag) List.Tag = tag;
    }

    private void ToggleTickBoxes()
    {
        _settings.TickBoxes = !_settings.TickBoxes; _settings.Save();
        foreach (var w in Application.Current.Windows.OfType<MainWindow>()) { w._ticking = false; w.UpdateTicks(); }   // every open window follows
        Flash(_settings.TickBoxes ? "Tick boxes on: tap a box to pick several items" : "Tick boxes off");
    }

    internal static bool OnTick(object? src)
    {
        for (var d = AsVisual(src as DependencyObject); d != null && d is not ListViewItem; d = System.Windows.Media.VisualTreeHelper.GetParent(d)) if (d is ToggleButton) return true;
        return false;
    }

    // ---------- column widths of the details view ----------

    private List<double> _widths = new();   // what the columns here last showed: an event that changes nothing is not a resize

    private void InitColumnWidths()
    {
        var cols = _grid.Columns.Take(ColumnNames.Length).ToList();
        if (_settings.ColumnWidths is { } w && w.Count == cols.Count)
            for (int i = 0; i < cols.Count; i++) if (double.IsFinite(w[i])) cols[i].Width = Math.Clamp(w[i], 30, 4000);
        _widths = cols.Select(c => c.Width).ToList();
        if (_settings.ColumnWidths?.All(double.IsFinite) == false) _settings.ColumnWidths = null;   // 1e999 by hand: nothing at all could be saved while it stayed
        if (_pick != null) return;   // a Save / Open window shows the widths but never changes them: it is much narrower
        foreach (var c in cols) ((INotifyPropertyChanged)c).PropertyChanged += (_, e) => { if (e.PropertyName == "ActualWidth") KeepColumnWidths(); };
        List.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) => { if ((e.OriginalSource as FrameworkElement)?.Name == "PART_HeaderGripper") _settings.Save(); }));
    }

    private void KeepColumnWidths()
    {
        if (InUsageColumns) return;   // the disk view fits its columns to the window: not widths you chose
        var w = _grid.Columns.Take(ColumnNames.Length).Select((c, i) =>
            c.ActualWidth >= 1 ? c.ActualWidth : _widths[i]).ToList();   // search results hide Type (width 0): keep what it was
        if (!w.All(x => double.IsFinite(x) && x >= 1)) return;
        if (w.SequenceEqual(_widths)) return;
        _widths = w; _settings.ColumnWidths = w; _settings.WidthsChanged = true;
    }

    // ---------- Redo (Ctrl+Y, Ctrl+Shift+Z): does again what Undo took back, never over anything else ----------

    private readonly List<UndoStep> _redo = new();

    private void Redo()
    {
        if (StillStepping()) return;
        if (_redo.Count == 0) { Flash("Nothing to redo"); return; }
        var u = _redo[^1]; _redo.RemoveAt(_redo.Count - 1);
        if (u.Redo is not { } again) { Flash("The " + u.Label + " can't be redone safely"); return; }
        var h = Hwnd; int before = _actions; _stepping = true; bool saidNo = false;
        RunOp(() =>
        {
            ShellOps.LastError = null; ShellOps.Cancelled = false; bool ok = again(h); saidNo = !ok && ShellOps.Cancelled;
            if (!ok && !saidNo && ShellOps.LastError == null) ShellOps.LastError = "Couldn't redo the " + u.Label;
            return ok;
        }, null, null, () => { _undo.Add(u); Flash("Redid " + u.Label); }, ended: () => { _stepping = false; if (saidNo && before == _actions) _redo.Add(u); });
    }

    private static bool Refuse(string why) { ShellOps.LastError = why; return false; }

    /// Redo of a new item or a copy: what Undo sent to the Recycle Bin comes back, unless something else has taken a name since.
    internal static bool BringBack(IReadOnlyList<string> gone, Func<IEnumerable<string>, bool> restore)
    {
        if (gone.Count == 0) return Refuse("Not redone: Undo found nothing to take away");
        if (gone.Any(Exists)) return Refuse("Not redone: something else has that name now");
        restore(gone);
        int back = gone.Count(Exists);
        return back == gone.Count || Refuse(back == 0 ? "Not redone: it is no longer in the Recycle Bin" : $"Only {back:N0} of {gone.Count:N0} came back from the Recycle Bin");
    }

    /// Sig for a file; for a folder, what is in it (how many, how big, the newest write). Null when it can't be read.
    internal static string? TreeSig(string p)
    {
        if (!Directory.Exists(p)) return Sig(p);
        long count = 0, size = 0, newest = 0; var todo = new Stack<DirectoryInfo>(); todo.Push(new DirectoryInfo(p));
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        try
        {
            while (todo.Count > 0)
                foreach (var x in todo.Pop().EnumerateFileSystemInfos("*", all))
                {
                    count++;
                    if (x is FileInfo f) { size += f.Length; newest = Math.Max(newest, f.LastWriteTimeUtc.Ticks); }
                    else if (x is DirectoryInfo d && d.LinkTarget == null) todo.Push(d);   // a junction is binned as itself
                }
        }
        catch { return null; }
        return $"{count}|{size}|{newest}";
    }

    /// Redo of a delete: only the very items Undo brought back, unchanged since, and only to the Recycle Bin.
    internal static bool DeleteAgain(IReadOnlyList<(string Path, string? Sig)> restored, Func<string, bool> canRecycle, Func<IEnumerable<string>, bool> delete)
    {
        if (restored.Count == 0 || restored.Any(x => x.Sig == null || TreeSig(x.Path) != x.Sig)) return Refuse("Not redone: the files have changed or moved since Undo");
        if (restored.Any(x => !canRecycle(x.Path))) return Refuse("Not redone: the Recycle Bin can't take it, so it would be deleted for good");
        return delete(restored.Select(x => x.Path));
    }

    /// Redo of a move: what Undo put back goes to the same place again, if it is all still there and the names are free.
    internal static bool MoveAgain(IReadOnlyList<(string From, string To)> moved, Func<IList<string>, string, bool> move)
    {
        if (moved.Count == 0 || moved.Any(x => !Exists(x.From))) return Refuse("Not redone: the files are no longer where Undo put them");
        if (moved.Any(x => Exists(x.To))) return Refuse("Not redone: something else has that name now");
        return moved.GroupBy(x => Path.GetDirectoryName(x.To)!).All(g => move(g.Select(x => x.From).ToList(), g.Key));
    }

    private void PushDelete(string what, List<string> p)
    {
        var restored = new List<(string Path, string? Sig)>();
        PushUndo("delete of " + what, _ =>
        {
            var taken = p.Where(Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);   // a name already in use again is not "brought back"
            bool ok = ShellOps.RestoreFromRecycleBin(p);
            restored = p.Where(x => !taken.Contains(x) && Exists(x)).Select(x => (x, TreeSig(x))).ToList();
            return ok;
        }, owner => DeleteAgain(restored, x => ShellOps.CanRecycle(x) && FileJob.FitsBin(x, out _), x => ShellOps.Delete(x, owner)));   // FitsBin: too big would ask to delete for good
    }
}
