using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace DeskDrawer;

/// Search: typing in the filter box narrows the open folder at once. Enter looks through everything inside it (from Home or This PC: through the whole PC)
/// and opens the results as their own place (Esc or Back returns). Results stream in while the search runs, best match first, under a banner that says
/// what is being searched and how far it has got. Several words must all match (in the name, or in a folder above it); case and accents don't matter.
/// The whole-PC search reads DeskBar's index of every file when DeskBar has made one (tens of milliseconds), and walks the disks itself when not.
public partial class MainWindow
{
    private const int IndexHits = 6000;   // from DeskBar's list only the best ones are read off the disk
    private const int MaxHits = 20000;   // shortcut: stops at 20,000 results; the banner says so and the words can be narrowed
    private GridViewColumn? _folderCol;

    private void Search_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string q = Search.Text.Trim(); if (_tab.Current is not { } cur) return;
            var f = ActiveFilter; if (q.Length == 0 && !f.Narrows) return;
            _tab.ForceLive = false; Navigate(SearchTag + SearchRootFor(cur) + "?" + q + f.Suffix); _armed = f; List.Focus(); e.Handled = true;
        }
        else if (e.Key == Key.Escape) { Search.Text = ""; _armed = new(); List.Focus(); e.Handled = true; }
    }

    private void SearchScope_Click(object s, RoutedEventArgs e) { if (_tab.Current is { } cur && IsSearch(cur)) Navigate(SearchTag + ThisPcTag + "?" + SearchParts(cur).Query + SearchFilter.Parse(cur).Suffix); }
    private void SearchStop_Click(object s, RoutedEventArgs e) => _tab.SearchStop?.Cancel();
    private void SearchLive_Click(object s, RoutedEventArgs e) { _tab.ForceLive = true; LoadTab(_tab); BindTab(); }

    /// Shows or hides the banner above the results, and makes room for it.
    private void ShowSearchBar()
    {
        bool on = InSearch || InUsage; UpdateSortHeaders(); SearchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed; List.Margin = new Thickness(0, on ? SearchBar.Height : 0, 0, 0);
        if (!on) return;
        SearchTitle.Text = _tab.SearchTitle; SearchDetail.Text = _tab.SearchDetail;
        SearchStopBtn.Visibility = _tab.Searching ? Visibility.Visible : Visibility.Collapsed;
        SearchLiveBtn.Visibility = InSearch && _tab.UsedIndex && !_tab.Searching ? Visibility.Visible : Visibility.Collapsed;
        SearchScopeBtn.Visibility = InUsage || SearchParts(_tab.Current!).Root == ThisPcTag ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class Progress { public long Scanned; public volatile string Where = ""; public int Found, Read, Online, Unread; public volatile bool Finished, Capped, Cut; public volatile string How = ""; public volatile string? Failure; }

    private void RunSearch(TabState tab, string path, bool showHidden, CancellationTokenSource cts, Action<List<FileEntry>, string?> done)
    {
        var (root, q) = SearchParts(path); var m = new Matcher(q); var f = SearchFilter.Parse(path); if (m.Tokens.Length == 0 && f.Narrows) f = f with { Inside = false };   // no words to look for: the date / size search alone
        bool everywhere = root == ThisPcTag; string scope = everywhere ? "this PC" : Mtp.Is(root) ? root[Mtp.Tag.Length..] : root;
        string what = !f.Any ? $"“{q}”" : q.Length > 0 ? $"“{q}” ({f.Describe()})" : f.Describe();
        var list = new List<FileEntry>(); var pending = new ConcurrentQueue<FileEntry>(); var prog = new Progress { Where = root };
        var stop = tab.SearchStop = CancellationTokenSource.CreateLinkedTokenSource(cts.Token); var clock = Stopwatch.StartNew(); bool bound = false;
        tab.Glyph = ""; tab.ByRelevance = true; tab.Searching = true; tab.SearchTitle = $"Searching {scope} for {what}"; tab.SearchDetail = "Starting…";
        if (m.Tokens.Length == 0 && !f.Narrows) { tab.Searching = false; tab.SearchDetail = ""; tab.SearchTitle = f.Inside ? "Type the words to look for inside files" : "Type a word to look for"; done(list, tab.SearchTitle); return; }

        Task.Run(() =>
        {
            try
            {
                var ix = everywhere && !tab.ForceLive && !f.Inside && m.Tokens.Length > 0 ? SharedIndex.Acquire() : null; tab.UsedIndex = ix != null;   // DeskBar's list has names only
                if (ix != null)
                {
                    try
                    {
                        prog.How = $"From DeskBar's list of all {ix.Count:N0} files and folders (updated {ix.Built:d MMM HH:mm}).";
                        int keep = f.Any ? MaxFilteredHits : IndexHits;   // filtered: every name match has to be looked at, not only the best ones
                        var hits = ix.Find(m, keep + 1, stop.Token); prog.Scanned = ix.Count; if (hits.Count > keep) { prog.Cut = true; hits.RemoveAt(keep); }
                        Parallel.ForEach(Partitioner.Create(hits, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { CancellationToken = stop.Token, MaxDegreeOfParallelism = 4 }, h =>
                        {
                            string p = ix.Path(h.Id); FileSystemInfo fi = ix.IsDir(h.Id) ? new DirectoryInfo(p) : new FileInfo(p);
                            if (!fi.Exists) return;   // gone since DeskBar's last scan
                            var fe = new FileEntry(fi) { Score = h.Score };
                            if (!f.Matches(fe.IsDir, fe.Modified, fe.Size)) return;
                            pending.Enqueue(fe); if (Interlocked.Increment(ref prog.Found) >= MaxHits) { prog.Capped = true; stop.Cancel(); }
                        });
                    }
                    finally { ix.Done(); }
                }
                else if (Mtp.Is(root)) { prog.How = f.Inside ? "A phone's files can't be read in place, so only names are searched." : "A phone answers slowly, so it is read folder by folder."; WalkPhone(root, m, f, pending, prog, stop); }
                else if (f.Inside)
                {
                    prog.How = everywhere ? "Your own files; Windows and program folders are left out." : "";
                    WalkInside(root, m, f, pending, prog, stop);
                }
                else
                {
                    if (everywhere) prog.How = m.Tokens.Length == 0 ? "Looking through every disk (Windows and program folders are left out)." : "DeskBar's list of files isn't there yet, so this looks through every disk itself and takes a while.";
                    WalkLive(root, m, f, pending, prog, stop);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { prog.Failure = ex is AggregateException a ? a.GetBaseException().Message : ex.Message; }
            finally { prog.Finished = true; }
        });

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Pump()
        {
            if (cts.IsCancellationRequested) { timer.Stop(); return; }   // you went somewhere else
            int before = list.Count; while (pending.TryDequeue(out var fe)) if (list.Count < MaxHits + 200) list.Add(fe);
            bool end = prog.Finished && pending.IsEmpty;
            if (list.Count > before)
            {
                var fresh = list.GetRange(before, list.Count - before);
                if (!bound) { bound = true; done(list, null); }   // the first results: the list appears
                else { tab.View?.Refresh(); IconCache.Request(fresh); }
            }
            int n = list.Count; double secs = clock.Elapsed.TotalSeconds;
            if (end)
            {
                timer.Stop(); tab.Searching = false; bool byUser = stop.IsCancellationRequested && !prog.Capped;
                if (!bound) done(list, prog.Failure ?? (byUser ? "Stopped before anything was found" : f.Any ? $"Nothing found in {scope}" : $"Nothing called “{q}” in {scope}"));
                tab.SearchTitle = prog.Failure != null ? $"The search didn't finish: {prog.Failure}" : byUser ? $"Stopped. {n:N0} found for {what} in {scope}" : n == 0 ? $"Nothing found for {what} in {scope}" : $"{n:N0} {(n == 1 ? "result" : "results")} for {what} in {scope}";
                string took = (secs < 10 ? secs.ToString("0.0#") : ((int)secs).ToString()) + " s", how = prog.How.Length > 0 ? prog.How + " " : "";
                tab.SearchDetail = how + Skips(f, prog) + (tab.UsedIndex ? $"Took {took}. " : $"Looked at {prog.Scanned:N0} items in {took}. ") + (prog.Capped ? $"Showing the first {MaxHits:N0}: add a word to narrow it down. " : prog.Cut ? $"Showing the best {IndexHits:N0}: add a word to narrow it down. " : "") + (n > 1 ? (m.Tokens.Length > 0 ? "Best first; click a column to sort." : f.Date.Length > 0 ? "Newest first; click a column to sort." : "Biggest first; click a column to sort.") : "");
            }
            else
            {
                tab.SearchTitle = $"Searching {scope} for {what}"; tab.SearchDetail = (prog.How.Length > 0 ? prog.How + " " : "") + Skips(f, prog) + $"{n:N0} found · {Interlocked.Read(ref prog.Scanned):N0} items looked at · now in {prog.Where}";
            }
            if (tab == _tab) { ShowSearchBar(); if (end) UpdateStatus(); else Status.Text = $"Searching… {n:N0} found"; }
        }
        timer.Tick += (_, _) => Pump(); timer.Start();
    }

    // ---------- the live walk ----------

    private static bool NeverLook(ReadOnlySpan<char> name) => name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);
    private static bool IsLink(string dir) { try { return new DirectoryInfo(dir).LinkTarget != null; } catch { return true; } }   // junctions and symlinks list things twice (and loop); OneDrive's online-only folders are not links

    private const int MaxFilteredHits = 100_000;   // shortcut: with a date or size filter, DeskBar's list is checked for at most this many name matches

    private static string Skips(SearchFilter f, Progress p) => !f.Inside ? "" :
        $"{p.Read:N0} files read inside. " + (p.Online > 0 ? $"{p.Online:N0} online-only {(p.Online == 1 ? "file" : "files")} skipped (not downloaded). " : "") + (p.Unread > 0 ? $"{p.Unread:N0} too big or unreadable. " : "") + (FileText.Pdf.Available ? "" : "PDFs can't be read on this PC. ");

    private static List<string> SearchStarts(string root)
    {
        if (root != ThisPcTag) return new() { root };
        var starts = new List<string>();
        foreach (var d in DriveInfo.GetDrives()) { try { if (CardSlots.Listed(d.Name) && d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable)) starts.Add(d.RootDirectory.FullName); } catch { } }
        return starts;
    }

    private static EnumerationOptions WalkOptions(bool recurse) => new() { RecurseSubdirectories = recurse, IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false, MaxRecursionDepth = 120 };   // hidden and system items included: this is a search

    /// Windows' and programs' own places: those at the top of a disk, and each user's AppData. A folder of yours that merely has such a name is searched.
    internal static bool SystemPlace(string dir)
    {
        string name = Path.GetFileName(dir); var up = Path.GetDirectoryName(dir);
        if (name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(Path.GetDirectoryName(up) ?? "").Equals("Users", StringComparison.OrdinalIgnoreCase);
        return up != null && up == Path.GetPathRoot(dir) && new[] { "Windows", "Program Files", "Program Files (x86)", "ProgramData" }.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static bool Recurse(ref FileSystemEntry e, bool skipSystem)
    {
        if (NeverLook(e.FileName) || (skipSystem && SystemPlace(Path.Join(e.Directory, e.FileName)))) return false;
        return (e.Attributes & FileAttributes.ReparsePoint) == 0 || !IsLink(Path.Join(e.Directory, e.FileName));
    }

    /// Walks the folder (or every disk) on several threads at once: each top-level folder is its own job.
    private static void WalkLive(string root, Matcher m, SearchFilter f, ConcurrentQueue<FileEntry> pending, Progress prog, CancellationTokenSource stop)
    {
        var starts = SearchStarts(root); bool skipSystem = root == ThisPcTag && m.Tokens.Length == 0;
        var units = new List<(string Dir, bool Recurse, string Start)>(); var opt = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var s in starts)
        {
            units.Add((s, false, s));   // what sits directly in it
            try { foreach (var sub in Directory.EnumerateDirectories(s, "*", opt)) if (!NeverLook(Path.GetFileName(sub)) && !(skipSystem && SystemPlace(sub)) && !IsLink(sub)) units.Add((sub, true, s)); } catch { }
        }
        Parallel.ForEach(units, new ParallelOptions { CancellationToken = stop.Token, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) }, u => Scan(u.Dir, u.Recurse, u.Start, m, f, skipSystem, pending, prog, stop));
    }

    /// A phone's folders, one after the other (it can only answer one question at a time), top folders first.
    private static void WalkPhone(string root, Matcher m, SearchFilter f, ConcurrentQueue<FileEntry> pending, Progress prog, CancellationTokenSource stop)
    {
        var todo = new Queue<string>(); todo.Enqueue(root); int rootLen = root.Length + 1;
        while (todo.Count > 0)
        {
            stop.Token.ThrowIfCancellationRequested();
            string dir = todo.Dequeue(); prog.Where = dir[Mtp.Tag.Length..]; int depth = 1; foreach (char c in dir) if (c == '\\') depth++;
            List<Mtp.Item> items; try { items = Mtp.Read(dir); } catch { continue; }   // a folder the phone will not open is skipped
            Interlocked.Add(ref prog.Scanned, items.Count);
            string within = dir.Length > rootLen ? dir[rootLen..] : "";
            foreach (var it in items)
            {
                if (it.IsDir) todo.Enqueue(dir + "\\" + it.Name);
                if ((m.Tokens.Length > 0 && !m.IsMatch(it.Name, within)) || !f.Matches(it.IsDir, it.Modified, it.Size)) continue;
                var fe = new FileEntry(dir + "\\" + it.Name, it.Name, it.IsDir, it.Size, it.Modified, it.Name.StartsWith('.')); fe.Score = m.Tokens.Length > 0 ? m.Score(it.Name, it.IsDir, depth, dir, false) : f.Score(fe);
                pending.Enqueue(fe);
                if (Interlocked.Increment(ref prog.Found) >= MaxHits) { prog.Capped = true; stop.Cancel(); return; }
            }
        }
    }

    private static void Scan(string dir, bool recurse, string start, Matcher m, SearchFilter f, bool skipSystem, ConcurrentQueue<FileEntry> pending, Progress prog, CancellationTokenSource stop)
    {
        var ct = stop.Token; int rootLen = start.TrimEnd('\\').Length + 1; long n = 0, lastTick = 0;
        var opt = WalkOptions(recurse);
        var items = new FileSystemEnumerable<FileEntry?>(dir, (ref FileSystemEntry e) =>
        {
            int depth = 1; foreach (char c in e.Directory) if (c == '\\') depth++;   // the number of backslashes in the full path: the same measure the index uses, so both rank alike
            var fe = new FileEntry(e.ToFileSystemInfo()); fe.Score = m.Tokens.Length > 0 ? m.Score(fe.Name, fe.IsDir, depth, e.Directory.ToString(), false) : f.Score(fe); return fe;
        }, opt)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                if ((++n & 0x1FFF) == 0) { Interlocked.Add(ref prog.Scanned, 0x2000); ct.ThrowIfCancellationRequested(); }
                if (m.Tokens.Length > 0 && !m.IsMatch(e.FileName, e.Directory.Length > rootLen ? e.Directory[rootLen..] : default)) return false;
                return !f.Narrows || f.Matches(e.IsDirectory, e.LastWriteTimeUtc.LocalDateTime, e.IsDirectory ? 0 : e.Length);
            },
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
            {
                if (!Recurse(ref e, skipSystem)) return false;
                long now = Environment.TickCount64; if (now - lastTick > 150) { lastTick = now; prog.Where = Path.Join(e.Directory, e.FileName); }   // for the banner: where it is now
                return true;
            },
        };
        foreach (var fe in items)
        {
            if (fe == null) continue;
            pending.Enqueue(fe);
            if (Interlocked.Increment(ref prog.Found) >= MaxHits) { prog.Capped = true; stop.Cancel(); return; }
        }
        Interlocked.Add(ref prog.Scanned, n & 0x1FFF);
    }

    /// Search results come from many folders: show where each one lives. The Type column steps aside and Folder takes the rest of the width
    /// (the list can't scroll sideways, so a fixed Folder column was cut off at the edge).
    private void ShowFolderColumn(bool on)
    {
        _folderCol ??= new GridViewColumn { Header = "Folder", Width = 320, DisplayMemberBinding = new Binding(nameof(FileEntry.Folder)) };
        bool has = _grid.Columns.Contains(_folderCol); var type = _grid.Columns[2];
        if (on && !has) { _typeWidth = type.Width; type.Width = 0; _grid.Columns.Add(_folderCol); List.SizeChanged += FitFolderColumn; }   // last, so the sort columns keep their places
        else if (!on && has) { _grid.Columns.Remove(_folderCol); type.Width = _typeWidth; List.SizeChanged -= FitFolderColumn; }
        if (on) FitFolderColumn(null, null);
    }

    private double _typeWidth = 130;
    private void FitFolderColumn(object? s, SizeChangedEventArgs? e)
    {
        if (_folderCol == null || !_grid.Columns.Contains(_folderCol)) return;
        double used = 0; foreach (var c in _grid.Columns) if (c != _folderCol) used += c.ActualWidth > 0 ? c.ActualWidth : c.Width;
        _folderCol.Width = Math.Max(160, List.ActualWidth - used - 34);   // 34: the scroll bar and the row padding
    }
}
