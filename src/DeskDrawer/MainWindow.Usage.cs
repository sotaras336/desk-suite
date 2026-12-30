using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeskDrawer;

/// "What's filling my disk": a folder's (or drive's) contents, biggest first, each with a bar for its share. It is an ordinary list, so opening goes
/// deeper, Back and Up work, and the right-click menu, Delete (to the Recycle Bin, Ctrl+Z) and Open file location are the usual ones.
public partial class MainWindow
{
    private const string UsageTag = "usage:";
    private static bool IsUsage(string? p) => p?.StartsWith(UsageTag, StringComparison.Ordinal) == true;
    private bool InUsage => IsUsage(_tab.Current);
    private static string UsageDir(string p) => p[UsageTag.Length..];
    private static string UsageName(string dir) => Path.GetFileName(dir.TrimEnd('\\')) is { Length: > 0 } leaf ? leaf : dir;

    /// The menu entry, for a real folder or drive.
    private void AddUsageItem(ItemCollection items, string path)
    {
        if (_pick != null || IsVirtual(path)) return;
        bool drive = Path.GetPathRoot(path) is { } r && r.TrimEnd('\\').Equals(path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        items.Add(MI(drive ? "What's filling my disk" : "What's filling this folder", "\uEB05", () =>
        {   // asked for again: count afresh, except when it is just going deeper in the disk view
            bool deeper = InUsage && path.StartsWith(UsageDir(_tab.Current!).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            if (!deeper && _tab.Usage is { Done: true }) _tab.Usage = null;
            Navigate(UsageTag + path);
        }));
    }

    /// Opening a folder from a disk view goes deeper in it. A link takes no space there: it opens as an ordinary folder.
    private static string Deeper(string? from, string dir) => IsUsage(from) && !UsageScan.IsLink(dir) ? UsageTag + dir : dir;

    /// One level up from a disk view or an ordinary folder, or null.
    private static string? Above(string? p) => IsUsage(p) ? Directory.GetParent(UsageDir(p!)) is { } a ? UsageTag + a.FullName : null
        : p != null && !IsVirtual(p) && Directory.GetParent(p) is { } d ? d.FullName : null;

    /// The folder on screen as a path to hand on (Properties, Copy path): the disk view's "usage:" is ours alone.
    private string? HereFolder => InUsage ? UsageDir(_tab.Current!) : _tab.Current;

    private GridViewColumn? _shareCol;
    private double _nameWidth, _dateWidth, _kindWidth;

    /// Name, Size and the share bar: the date and type columns step aside.
    private void ShowUsageColumns(bool on)
    {
        _shareCol ??= new GridViewColumn { Header = "Share of this folder", Width = 240, CellTemplate = (DataTemplate)FindResource("ShareTpl") };
        if (on == _grid.Columns.Contains(_shareCol)) return;
        var date = _grid.Columns[1]; var kind = _grid.Columns[2];
        if (on) { _nameWidth = _grid.Columns[0].Width; _dateWidth = date.Width; _kindWidth = kind.Width; date.Width = 0; kind.Width = 0; _grid.Columns.Add(_shareCol); List.SizeChanged += FitUsageColumns; FitUsageColumns(null, null); }
        else { List.SizeChanged -= FitUsageColumns; _grid.Columns.Remove(_shareCol); _grid.Columns[0].Width = _nameWidth; date.Width = _dateWidth; kind.Width = _kindWidth; }
    }

    /// The list can't scroll sideways: in a narrow or split window Name gives way first, then the bar gets shorter, so the percentage stays in view.
    /// These widths are the disk view's own and are never saved (KeepColumnWidths).
    private void FitUsageColumns(object? s, SizeChangedEventArgs? e)
    {
        if (!InUsageColumns || List.ActualWidth <= 0) return;
        double room = List.ActualWidth - 34 - _grid.Columns[3].Width;   // 34: the scroll bar and the row padding
        double share = Math.Clamp(room - 160, 120, 240);
        _grid.Columns[0].Width = Math.Clamp(room - share, 100, Math.Max(100, _nameWidth));
        _shareCol!.Width = share; _shareCol.Header = share < 180 ? "Share" : "Share of this folder"; List.Resources["ShareBarW"] = Math.Min(150, share - 70);
    }

    private bool InUsageColumns => _shareCol != null && _grid.Columns.Contains(_shareCol);

    private void LoadUsage(TabState tab, string path, CancellationTokenSource cts, Action<List<FileEntry>, string?> done)
    {
        string dir = UsageDir(path);
        var scan = tab.Usage; var node = scan is { Cts.IsCancellationRequested: false } ? scan.Find(dir) : null;
        bool again = node != null;
        if (node == null) { scan?.Stop(); scan = tab.Usage = new UsageScan(dir); node = scan.Tree; scan.Start(); }
        var counted = scan!; var at = node;
        tab.ByRelevance = true; tab.Searching = !counted.Done; tab.SearchStop = counted.Cts;
        UsageBanner(tab, counted, at, dir);

        Task.Run(() =>
        {
            var list = new List<FileEntry>(); string? error = null;
            try
            {
                if (again && !counted.Later(at, dir)) counted.Reconcile(at, dir, cts.Token);   // something may have been deleted or restored since it was counted
                foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var fe = new FileEntry(fi);
                    if (fi is FileInfo f) { try { fe.SetFolderSize(UsageScan.OnDisk(f.Attributes, f.Length)); } catch { } }
                    list.Add(fe);
                }
                FillUsage(list, at);
            }
            catch (OperationCanceledException) { return; }
            catch (UnauthorizedAccessException) { error = "You don't have permission to open this folder."; }
            catch (Exception ex) { error = ex.Message; }
            Dispatcher.BeginInvoke(() =>
            {
                if (cts.IsCancellationRequested) return;
                done(list, error);
                WatchUsage(tab, path, counted, at, list, cts.Token);   // also when the folder can't be listed: otherwise the banner stayed on "Counting" for good
            });
        });
    }

    /// Puts the counted sizes on the rows. True when any changed.
    private static bool FillUsage(List<FileEntry> rows, UsageNode node)
    {
        var dirs = node.Children(); long total = Interlocked.Read(ref node.Total); bool changed = false;
        foreach (var row in rows)
        {
            if (row.IsDir)
            {
                long bytes = dirs.TryGetValue(row.Name, out var child) ? Interlocked.Read(ref child.Total) : 0;
                if (bytes != row.Size || row.SizeText.Length == 0) { row.SetFolderSize(bytes); changed = true; }
            }
            row.Score = row.Size; row.SetShare(total > 0 ? (double)row.Size / total : 0);
        }
        return changed;
    }

    /// While the count runs: sizes and bars grow in place. The order is only redone while you are not pointing at or holding anything, and at the end.
    private void WatchUsage(TabState tab, string path, UsageScan scan, UsageNode node, List<FileEntry> rows, CancellationToken ct)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        bool unsorted = false;
        void Tick()
        {
            if (ct.IsCancellationRequested || tab.Current != path || tab.Usage != scan) { timer.Stop(); return; }
            bool over = !scan.Done && !scan.Cts.IsCancellationRequested;
            unsorted |= FillUsage(rows, node);
            if (unsorted && (!over || tab != _tab || (!List.IsMouseOver && List.SelectedItems.Count == 0))) { if (tab.View is { } view && OutOfOrder(view)) view.Refresh(); unsorted = false; }
            tab.Searching = over; UsageBanner(tab, scan, node, UsageDir(path));
            if (tab == _tab) ShowSearchBar();
            if (!over) { timer.Stop(); if (tab == _tab) UpdateStatus(); }
        }
        timer.Tick += (_, _) => Tick(); timer.Start(); Tick();
    }

    /// Redoing the order rebuilds every row, up to a second of frozen window on a busy PC: only when a row is really out of place.
    private static bool OutOfOrder(System.Windows.Data.ListCollectionView view)
    {
        if (view.CustomSort is not { } order) return true;
        object? was = null;
        foreach (var row in view) { if (was != null && order.Compare(was, row) > 0) return true; was = row; }
        return false;
    }

    private static void UsageBanner(TabState tab, UsageScan scan, UsageNode node, string dir)
    {
        long total = Interlocked.Read(ref node.Total); string size = FileEntry.FormatSize(total), name = dir.TrimEnd('\\').Length == 2 ? dir.TrimEnd('\\') : "“" + UsageName(dir) + "”";
        bool stopped = !scan.Done && scan.Cts.IsCancellationRequested;
        tab.SearchTitle = scan.Done ? $"What's filling {name} · {size}" : stopped ? $"Stopped. At least {size} in {name}" : $"Counting {name}… {size} so far";
        if (!scan.Done && !stopped) { tab.SearchDetail = $"{Interlocked.Read(ref scan.Items):N0} items looked at · now in {scan.Where}"; return; }
        var say = new List<string>();   // what matters most first: a narrow window cuts the end off
        if (scan.Done && Path.GetPathRoot(dir)?.TrimEnd('\\').Equals(dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var d = new DriveInfo(dir); long used = d.TotalSize - d.TotalFreeSpace;
                say.Add(used > total ? $"{FileEntry.FormatSize(used)} is used: {FileEntry.FormatSize(used - total)} couldn't be counted (protected files)."
                                     : $"{FileEntry.FormatSize(used)} is used; some Windows files are counted twice.");
            }
            catch { }
        }
        if (scan.Denied > 0) say.Add($"{scan.Denied:N0} {(scan.Denied == 1 ? "folder" : "folders")} couldn't be opened.");
        if (scan.Online > 0) say.Add($"{scan.Online:N0} online-only {(scan.Online == 1 ? "file takes" : "files take")} no space.");
        if (scan.Done && node == scan.Tree) say.Add($"{Interlocked.Read(ref scan.Items):N0} items in {scan.Clock.Elapsed.TotalSeconds:0.0} s.");
        tab.SearchDetail = string.Join(" ", say);
    }
}
