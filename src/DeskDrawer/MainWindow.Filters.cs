using System.Collections.Concurrent;
using System.IO;
using System.IO.Enumeration;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskDrawer;

/// The search filters: date, size, "Inside files". The three buttons sit under the filter box, in the empty end of the command bar (so nothing
/// moves when they come), and only while a search is in use: the box has the keyboard or words in it, or results are showing.
public partial class MainWindow
{
    private SearchFilter _armed = new();   // chosen before there was anything to run it on ("Inside files" with an empty box): Enter uses it
    private bool _chipMenu;
    private TextBox? _from, _to;
    private string _chipsShown = "";

    /// The filter of the results on screen, else what has been chosen for the next search.
    private SearchFilter ActiveFilter => _armed is not { Date: "custom", From: null, To: null } && _tab?.Current is { } p && IsSearch(p) ? SearchFilter.Parse(p) : _armed;   // custom days not typed yet: show their boxes

    private void InitFilterBar()
    {
        Search.IsKeyboardFocusWithinChanged += (_, _) => Dispatcher.BeginInvoke(UpdateFilterBar);   // after focus has landed: clicking a filter button must not hide it
        FilterBar.IsKeyboardFocusWithinChanged += (_, _) => Dispatcher.BeginInvoke(UpdateFilterBar);
        ((FrameworkElement)CmdBar.Parent).SizeChanged += (_, e) => { if (e.WidthChanged) FitFilterBar(); };
    }

    private void UpdateFilterBar()
    {
        if (_tab == null) return;
        bool on = Search.IsKeyboardFocusWithin || Search.Text.Length > 0 || InSearch || FilterBar.IsKeyboardFocusWithin || _chipMenu || _armed.Any;
        FilterBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) BuildChips();
        FitFilterBar();
    }

    private void BuildChips()
    {
        var f = ActiveFilter; string want = f.Suffix;
        if (want == _chipsShown && FilterBar.Children.Count > 0) return;
        _chipsShown = want; FilterBar.Children.Clear(); _from = _to = null;

        var date = Chip("\uE787", f.Date.Length == 0 ? "Any date" : f.Date == "custom" ? "Custom" : f.DateLabel, "When it was last changed", f.Date.Length > 0, true);
        date.Click += (_, _) => ChipMenu(date, SearchFilter.Dates.Select(d => (d.Label, f.Date == d.Id, (Action)(() => SetFilter(ActiveFilter with { Date = d.Id, From = null, To = null })))));
        if (f.Date == "custom")
        {
            _from = DayBox(f.From, "From", "From this day (Enter)");
            var dash = new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) }; dash.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
            FilterBar.Children.Add(dash);
            _to = DayBox(f.To, "To", "Up to and including this day (Enter)");
        }
        var size = Chip("\uE7B8", SearchFilter.Sizes[f.Size].Label, "How big the file is (folders are left out)", f.Size > 0, true);
        size.Click += (_, _) => ChipMenu(size, SearchFilter.Sizes.Select((s, i) => (s.Label, f.Size == i, (Action)(() => SetFilter(ActiveFilter with { Size = i })))));
        var inside = Chip(f.Inside ? Check : "\uE8A5", "Inside files", "Also look for the words inside text, code, Word, Excel, PowerPoint and PDF files. Online-only files are not downloaded", f.Inside, false);
        inside.Click += (_, _) => SetFilter(ActiveFilter with { Inside = !ActiveFilter.Inside });
    }

    /// A narrow window has no empty end: whole buttons step aside (file actions first; right-click and the keys still do them) instead of being cut off.
    private void FitFilterBar()
    {
        var buttons = CmdBar.Children.OfType<FrameworkElement>().ToList();
        foreach (var b in buttons) b.Visibility = Visibility.Visible;
        if (FilterBar.Visibility != Visibility.Visible || CmdBar.Parent is not FrameworkElement { ActualWidth: > 0 } row) return;
        var any = new Size(double.PositiveInfinity, double.PositiveInfinity); FilterBar.Measure(any);
        foreach (var b in buttons) { CmdBar.Measure(any); if (CmdBar.DesiredSize.Width + FilterBar.DesiredSize.Width <= row.ActualWidth) break; b.Visibility = Visibility.Collapsed; }
        foreach (var b in buttons.Where(x => x.Visibility == Visibility.Visible)) { if (b is Border) b.Visibility = Visibility.Collapsed; else break; }   // no divider left standing first
    }

    private Button Chip(string glyph, string label, string tip, bool set, bool chevron)
    {
        var b = Cmd(glyph, label, tip, _ => { }, chevron); b.Focusable = false; b.Height = 32;   // the keyboard stays in the filter box
        var back = new Border { Child = b, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        if (set) back.SetResourceReference(Border.BackgroundProperty, "Select");   // a chosen filter stands out
        FilterBar.Children.Add(back);
        return b;
    }

    private void ChipMenu(Button at, IEnumerable<(string Label, bool On, Action Pick)> entries)
    {
        var m = DropDown(at);
        foreach (var (label, on, pick) in entries.ToList()) m.Items.Add(MI(label, on ? Check : "", pick));
        _chipMenu = true; m.Closed += (_, _) => { _chipMenu = false; Dispatcher.BeginInvoke(UpdateFilterBar); };
        _lastMenu = m; m.IsOpen = true;
    }

    /// One end of a custom range, added to the bar; the grey word shows while it is empty.
    private TextBox DayBox(DateTime? day, string word, string tip)
    {
        var t = new TextBox { Style = (Style)FindResource("Field"), Width = 98, Text = day?.ToString("d") ?? "", ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(t, tip);
        t.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { ApplyCustomDates(); e.Handled = true; }
            else if (e.Key == Key.Escape) { SetFilter(ActiveFilter with { Date = "", From = null, To = null }); List.Focus(); e.Handled = true; }
        };
        var hint = new TextBlock { Text = word, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), Visibility = t.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
        t.TextChanged += (_, _) => hint.Visibility = t.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var box = new Grid(); box.Children.Add(t); box.Children.Add(hint); FilterBar.Children.Add(box);
        return t;
    }

    private void ApplyCustomDates()
    {
        static DateTime? Day(string s) => DateTime.TryParse(s.Trim(), out var d) ? d.Date : null;
        var from = Day(_from?.Text ?? ""); var to = Day(_to?.Text ?? "");
        if (from == null && !string.IsNullOrWhiteSpace(_from?.Text) || to == null && !string.IsNullOrWhiteSpace(_to?.Text)) { Flash($"Type a date like {DateTime.Today:d}"); return; }
        if (from is { } a && to is { } b && a > b) (from, to) = (b, a);
        SetFilter(ActiveFilter with { Date = "custom", From = from, To = to });
    }

    /// A filter was chosen: run (or re-run) the search with it. With nothing to search by yet, it waits for Enter.
    private void SetFilter(SearchFilter f)
    {
        if (_tab.Current is not { } cur) return;
        string typed = Search.Text.Trim(), q = typed.Length > 0 ? typed : IsSearch(cur) ? SearchParts(cur).Query : "";
        string root = SearchRootFor(cur);
        _armed = f;
        bool waiting = f.Date == "custom" && f.From == null && f.To == null;   // the two days are still to be typed
        if (!waiting && (f.Narrows || (f.Inside && q.Length > 0) || (IsSearch(cur) && q.Length > 0))) { _tab.ForceLive = false; Navigate(SearchTag + root + "?" + q + f.Suffix, push: !IsSearch(cur)); _armed = f; }
        else if (IsSearch(cur) && !waiting) { Navigate(root); _armed = f; }
        _chipsShown = "\0"; UpdateFilterBar();
        if (waiting) Dispatcher.BeginInvoke(() => _from?.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// Where a search started here looks: this folder, or the whole PC from Home, This PC, Recent and the like.
    private string SearchRootFor(string cur) => IsSearch(cur) ? SearchParts(cur).Root : IsUsage(cur) ? UsageDir(cur) : IsPage(cur) || Places.Is(cur) ? ThisPcTag : cur;

    // ---------- looking inside files ----------

    /// One walk over everything under the search root; the files that pass the date and size filters and can be read are opened on a few threads.
    private static void WalkInside(string root, Matcher m, SearchFilter f, ConcurrentQueue<FileEntry> pending, Progress prog, CancellationTokenSource stop)
    {
        var ct = stop.Token; bool everywhere = root == ThisPcTag;
        IEnumerable<(FileEntry Entry, bool Named)> Candidates()
        {
            foreach (var start in SearchStarts(root))
            {
                int rootLen = start.TrimEnd('\\').Length + 1;
                var items = new FileSystemEnumerable<(FileEntry, bool)>(start, (ref FileSystemEntry e) =>
                {
                    bool named = m.IsMatch(e.FileName, e.Directory.Length > rootLen ? e.Directory[rootLen..] : default);
                    return (new FileEntry(e.ToFileSystemInfo()), named);
                }, WalkOptions(true))
                {
                    ShouldIncludePredicate = (ref FileSystemEntry e) =>
                    {
                        ct.ThrowIfCancellationRequested(); Interlocked.Increment(ref prog.Scanned);
                        if (!f.Matches(e.IsDirectory, e.LastWriteTimeUtc.LocalDateTime, e.IsDirectory ? 0 : e.Length)) return false;
                        if (m.IsMatch(e.FileName, e.Directory.Length > rootLen ? e.Directory[rootLen..] : default)) return true;
                        return !e.IsDirectory && FileText.CanRead(Path.GetExtension(e.FileName.ToString()));
                    },
                    ShouldRecursePredicate = (ref FileSystemEntry e) => Recurse(ref e, everywhere),   // the whole PC: your own files, not Windows' and programs' (slow to read, never what was meant)
                };
                foreach (var c in items) yield return c;
            }
        }
        var opt = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6) };
        Parallel.ForEach(Partitioner.Create(Candidates(), EnumerablePartitionerOptions.NoBuffering), opt, c =>
        {
            var (fe, named) = c;
            if (!named)
            {
                if (fe.IsDir) return;
                FileAttributes a; try { a = File.GetAttributes(fe.FullPath); } catch { return; }
                if (FileText.IsOnlineOnly(a)) { Interlocked.Increment(ref prog.Online); return; }   // opening it would download it
                prog.Where = fe.FullPath;
                var found = new bool[m.Tokens.Length]; FileText.Mark(fe.Name, m.Tokens, found);
                bool? has = FileText.Contains(fe.FullPath, fe.Size, m.Tokens, found, ct);
                if (has == null) { Interlocked.Increment(ref prog.Unread); return; }
                Interlocked.Increment(ref prog.Read);
                if (has != true) return;
            }
            fe.Score = named ? m.Score(fe.Name, fe.IsDir, fe.FullPath.Count(ch => ch == '\\'), fe.Folder, false) : 30 - Math.Min(20, fe.FullPath.Count(ch => ch == '\\'));
            pending.Enqueue(fe);
            if (Interlocked.Increment(ref prog.Found) >= MaxHits) { prog.Capped = true; stop.Cancel(); }
        });
    }
}
