using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DeskDrawer;

/// Part of --selftest: browsing and search (renaming a selection, grouped icon views, background tabs, big selections, thumbnails after re-sorting, views of
/// virtual places, Quick Look pictures, sidebar double-click, renaming off screen, search words).
public static partial class SelfTest
{
    internal static void BrowseTest(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "dd-browse-" + Guid.NewGuid().ToString("N")[..8]);
        bool keep = Settings.NoSave; Settings.NoSave = true; MainWindow? w = null;
        var thrown = new List<string>();
        void Caught(object s, DispatcherUnhandledExceptionEventArgs e) { thrown.Add(e.Exception.GetType().Name + ": " + e.Exception.Message); e.Handled = true; }
        Application.Current.DispatcherUnhandledException += Caught;
        try
        {
            Directory.CreateDirectory(root); ShellOps.Silent = true; Theme.Load(Settings.Load().Theme); Theme.Apply();
            w = new MainWindow { Left = -32000, Top = 0, Width = 1100, Height = 700, ShowInTaskbar = false, ShowActivated = false, WindowState = WindowState.Normal };
            w.Show(); Until(() => w.IsLoaded, 5000); Pump(800);
            w.BrowseSelfTest(root, thrown, check);
        }
        catch (Exception ex) { check("browse: no exception", false, ex.ToString()); }
        finally
        {
            try { w?.Close(); } catch { }
            Application.Current.DispatcherUnhandledException -= Caught; Settings.NoSave = keep; try { Directory.Delete(root, true); } catch { }
        }
        BrowseSearch(check);
    }

    /// A tiny index in DeskBar's format: 40 files that match the longest word, and Invoices\2024.pdf.
    private static void BrowseSearch(Action<string, bool, string> check)
    {
        string file = Path.Combine(Path.GetTempPath(), "dd-browse-index-" + Guid.NewGuid().ToString("N")[..6] + ".bin");
        try
        {
            var low = new List<byte>(); var orig = new List<byte>(); var noff = new List<uint>(); var ooff = new List<uint>(); var parent = new List<uint>(); var dir = new List<byte>();
            uint Add(uint par, string name, bool d)
            {
                noff.Add((uint)low.Count); ooff.Add((uint)orig.Count); low.AddRange(Encoding.UTF8.GetBytes(Matcher.Fold(name) + "\n")); orig.AddRange(Encoding.UTF8.GetBytes(name + "\n")); parent.Add(par); dir.Add(d ? (byte)1 : (byte)0);
                return (uint)parent.Count - 1;
            }
            const uint top = 0x80000000u;
            for (int i = 0; i < 40; i++) Add(top, $"invoices 2024 copy {i}.txt", false);
            uint inv = Add(top, "Invoices", true); uint want = Add(inv, "2024.pdf", false); uint one = Add(top, "q.txt", false);
            byte[] roots = Encoding.UTF8.GetBytes("C:\\Users\\me\0"); uint c = (uint)parent.Count;
            using (var w = new BinaryWriter(File.Create(file)))
            {
                ulong total = 56 + 4ul * (c + 1) * 2 + 4ul * c + c + (ulong)low.Count + (ulong)orig.Count + (ulong)roots.Length;
                w.Write(Encoding.ASCII.GetBytes("DB3IDX2\0")); w.Write(2u); w.Write(c); w.Write(1u); w.Write(0u);
                w.Write((ulong)low.Count); w.Write((ulong)orig.Count); w.Write((ulong)roots.Length); w.Write(total);
                foreach (var x in noff) w.Write(x); w.Write((uint)low.Count); foreach (var x in ooff) w.Write(x); w.Write((uint)orig.Count);
                foreach (var x in parent) w.Write(x); w.Write(dir.ToArray()); w.Write(low.ToArray()); w.Write(orig.ToArray()); w.Write(roots);
            }
            using var ix = SharedIndex.OpenFile(file);
            if (ix == null) { check("J search index", false, "could not map the test index"); return; }
            var hits = ix.Find(new Matcher("invoices 2024"), 6000, CancellationToken.None);
            check("J search: \"invoices 2024\" finds Invoices\\2024.pdf", hits.Any(h => h.Id == want), $"({hits.Count} hits)");
            var single = ix.Find(new Matcher("q"), 6000, CancellationToken.None);
            check("J search: a one-letter search finds q.txt", single.Any(h => h.Id == one), $"({single.Count} hits)");
        }
        finally { try { File.Delete(file); } catch { } }
    }
}

public partial class MainWindow
{
    private static void Png(string path, Color colour, int w = 40, int h = 30)
    {
        var dv = new DrawingVisual(); using (var dc = dv.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(colour), null, new Rect(0, 0, w, h));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); rtb.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb)); using var fs = File.Create(path); enc.Save(fs);
    }

    private static IEnumerable<T> All<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var c = VisualTreeHelper.GetChild(d, i); if (c is T t) yield return t; foreach (var x in All<T>(c)) yield return x; }
    }

    internal void BrowseSelfTest(string root, List<string> thrown, Action<string, bool, string> check)
    {
        string Dir(string n) { var p = Path.Combine(root, n); Directory.CreateDirectory(p); return p; }
        void Go(string p, int items) { Navigate(p); SelfTest.Until(() => _tab.Entries != null && !_tab.Loading && _tab.Entries.Count >= items, 15000); SelfTest.Pump(500); }
        FileEntry E(string name) => _tab.Entries!.First(x => x.Name == name);
        void Part(string name, Action run) { thrown.Clear(); try { run(); } catch (Exception ex) { check(name + ": no exception", false, ex.GetType().Name + " " + ex.Message); } }

        Part("A", () =>
        {
            var a = Dir("a"); foreach (var n in new[] { "x.txt", "y.txt", "z.txt" }) File.WriteAllText(Path.Combine(a, n), n);
            Go(a, 3); SetViewMode("Details"); List.SelectAll(); RenameSelection(); var first = (FileEntry)List.SelectedItem; CommitRename(first); SelfTest.Pump(700);
            var names = Directory.GetFiles(a).Select(Path.GetFileName).Order().ToList();
            check("A group rename left unchanged renames nothing", names.SequenceEqual(new[] { "x.txt", "y.txt", "z.txt" }), "(" + string.Join(", ", names) + ")");
        });

        Part("K", () =>
        {
            var k = Dir("k"); File.WriteAllText(Path.Combine(k, "one.txt"), ""); Go(k, 1);
            var one = E("one.txt"); BeginRename(one); SelfTest.Pump(400); one.EditName = "half typed";
            RunOp(() => true, null, k); SelfTest.Pump(900);
            var now = _tab.Entries!.FirstOrDefault(x => x.IsRenaming);
            check("K a name being typed survives a finished copy/delete", now != null && now.EditName == "half typed", now == null ? "(rename gone)" : "(" + now.EditName + ")");
            foreach (var x in _tab.Entries!) x.IsRenaming = false;
        });

        Part("K2", () =>
        {
            var k = Dir("k2"); File.WriteAllText(Path.Combine(k, "one.txt"), ""); Go(k, 1);
            var one = E("one.txt"); BeginRename(one); SelfTest.Pump(400); one.EditName = "two.txt";
            NewTab(k); SelfTest.Pump(900);
            check("K2 a name being typed is applied when another tab opens", File.Exists(Path.Combine(k, "two.txt")) && !one.IsRenaming, "");
            CloseTab(_tab); SelfTest.Pump(300);
        });

        Part("B", () =>
        {
            var b = Dir("b");
            for (int i = 0; i < 8; i++) { var p = Path.Combine(b, $"p{i}.png"); Png(p, Colors.Teal); if (i >= 4) File.SetLastWriteTime(p, DateTime.Now.AddDays(-400)); }
            Go(b, 8);
            foreach (var mode in new[] { "Icons", "Tiles", "List" })
            {
                thrown.Clear(); SetGroup(""); SetViewMode(mode, 96); SelfTest.Pump(300);
                SetGroup("Date modified"); SelfTest.Pump(2500);
                var shown = All<ListViewItem>(List).Where(i => i.IsVisible).Select(i => (i.DataContext as FileEntry)?.Name).Distinct().Count();
                var rects = All<ListViewItem>(List).Where(i => i.IsVisible).Select(i => i.TransformToAncestor(List).TransformBounds(new Rect(0, 0, i.ActualWidth, i.ActualHeight))).ToList();
                bool overlap = rects.Any(r => rects.Count(o => Math.Abs(o.X - r.X) < 2 && Math.Abs(o.Y - r.Y) < 2) > 1);
                check($"B grouped {mode} view shows every item once", thrown.Count == 0 && shown == 8 && !overlap, $"({shown}/8 shown, overlap {overlap}, {thrown.Count} errors {thrown.FirstOrDefault()})");
                if (mode != "List") check($"B grouped {mode} view: thumbnails in every group", _tab.Entries!.All(e => e.ThumbPx > 0), $"({_tab.Entries!.Count(e => e.ThumbPx > 0)}/8)");
                foreach (var e in _tab.Entries!) e.DropThumb();
            }
            SetGroup(""); SetViewMode("Details"); SelfTest.Pump(300);
        });

        Part("B2", () =>
        {
            var g = Dir("g"); for (int i = 0; i < 600; i++) { var p = Path.Combine(g, $"m{i:000}.txt"); File.WriteAllText(p, ""); if (i >= 300) File.SetLastWriteTime(p, DateTime.Now.AddDays(-400)); }
            Go(g, 600); thrown.Clear(); SetViewMode("Icons", 96); SetGroup("Date modified"); SelfTest.Pump(1500);
            var last = (FileEntry)List.Items[List.Items.Count - 1]; List.ScrollIntoView(last); SelfTest.Pump(700);
            var row = All<ListViewItem>(List).FirstOrDefault(i => i.DataContext == last && i.IsVisible);
            double y = row == null ? -1 : row.TransformToAncestor(List).Transform(new Point()).Y;
            check("B big grouped folder: the last file can be scrolled to", thrown.Count == 0 && row != null && y >= 0 && y < List.ActualHeight, $"(y {y:0} of {List.ActualHeight:0}, {thrown.Count} errors {thrown.FirstOrDefault()})");
            var first = (FileEntry)List.Items[0]; List.SelectedItem = first; RenameSelection(); SelfTest.Pump(900);
            check("I F2 on a file scrolled out of view, grouped", All<TextBox>(List).Any(t => t.DataContext == first && t.IsVisible), "");
            foreach (var x in _tab.Entries!) x.IsRenaming = false; SetGroup(""); SetViewMode("Details"); SelfTest.Pump(300);
            var h = Dir("h"); for (char c = 'a'; c <= 'z'; c++) for (int i = 0; i < 30; i++) File.WriteAllText(Path.Combine(h, $"{c}{i:00}.txt"), "");
            Go(h, 780); foreach (var mode in new[] { "Icons", "Details" })
            {
                SetViewMode(mode, 96); SetGroup("Name"); SelfTest.Pump(1500); FindScroll(List)?.ScrollToTop(); SelfTest.Pump(500);
                var z = E("z29.txt"); List.ScrollIntoView(z); SelfTest.Pump(900);
                var zr = All<ListViewItem>(List).FirstOrDefault(i => i.DataContext == z && i.IsVisible);
                double zy = zr == null ? -1 : zr.TransformToAncestor(List).Transform(new Point()).Y;
                check($"B 26 headings ({mode}): the last file can be scrolled to", thrown.Count == 0 && zr != null && zy >= 0 && zy < List.ActualHeight, $"(y {zy:0} of {List.ActualHeight:0}, {thrown.Count} errors {thrown.FirstOrDefault()})");
                SetGroup("");
            }
            SetViewMode("Details"); SelfTest.Pump(300);
        });

        Part("G", () =>
        {
            var p = Path.Combine(Dir("q"), "photo.jpg");
            void Jpeg(int w, int h, ushort orientation)
            {
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); var md = new BitmapMetadata("jpg"); md.SetQuery("/app1/ifd/{ushort=274}", orientation);
                var enc = new JpegBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb, null, md, null)); using var fs = File.Create(p); enc.Save(fs);
            }
            Jpeg(80, 40, 6); var one = QuickLook.LoadPicture(p, 80);
            check("G a sideways phone photo is shown upright", one.PixelHeight > one.PixelWidth, $"({one.PixelWidth}x{one.PixelHeight})");
            Jpeg(80, 20, 1); var two = QuickLook.LoadPicture(p, 80);
            check("G an edited picture is read again", two.PixelHeight == 20, $"({two.PixelWidth}x{two.PixelHeight})");
        });

        Part("C", () =>
        {
            var c1 = Dir("c1"); var c2 = Dir("c2"); File.WriteAllText(Path.Combine(c1, "old.txt"), ""); File.WriteAllText(Path.Combine(c1, "gone.txt"), "");
            Go(c1, 2); var t1 = _tab; NewTab(c2); SelfTest.Pump(700); var t2 = _tab;
            File.WriteAllText(Path.Combine(c1, "new.txt"), ""); File.Delete(Path.Combine(c1, "gone.txt")); SelfTest.Pump(300);
            Activate(t1); SelfTest.Pump(1500);
            var names = _tab.Entries!.Select(x => x.Name).Order().ToList();
            check("C a background tab is up to date when you switch to it", names.SequenceEqual(new[] { "new.txt", "old.txt" }), "(" + string.Join(", ", names) + ")");
            CloseTab(t2); SelfTest.Pump(300);
        });

        Part("D", () =>
        {
            var d = Dir("d"); for (int i = 0; i < 4000; i++) File.WriteAllText(Path.Combine(d, $"f{i:0000}.txt"), "");
            Go(d, 4000); SetViewMode("Details"); SelfTest.Pump(300);
            var sw = System.Diagnostics.Stopwatch.StartNew(); List.SelectAll(); Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            long all = sw.ElapsedMilliseconds; sw.Restart();
            var before = _tab.Entries; ReloadActive(); SelfTest.Until(() => _tab.Entries != before && List.SelectedItems.Count == 4000, 120000); Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            long f5 = sw.ElapsedMilliseconds;
            check("D re-selecting 4,000 files after F5 takes under 2 s", List.SelectedItems.Count == 4000 && f5 < 2000, $"(select all {all} ms, F5 with all selected {f5} ms)");
            List.UnselectAll();
            List.SelectedItem = List.Items[0]; sw.Restart(); InvertSelection(); Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            check("D invert selection", List.SelectedItems.Count == 3999 && sw.ElapsedMilliseconds < 1000, $"({List.SelectedItems.Count} selected in {sw.ElapsedMilliseconds} ms)");
            List.UnselectAll();
        });

        Part("E", () =>
        {
            var e = Dir("e"); for (int i = 0; i < 200; i++) Png(Path.Combine(e, $"img{i:000}.png"), Colors.Orange);
            Go(e, 200); SetViewMode("Icons", 96);
            void Settle() { SelfTest.Pump(700); SelfTest.Until(() => Plain() == 0, 12000); }
            int Plain() => All<ListViewItem>(List).Where(i => i.IsVisible && i.TransformToAncestor(List).Transform(new Point()).Y is > 0 and < 300).Count(i => i.DataContext is FileEntry { ThumbPx: 0 });
            Settle(); check("E thumbnails at the start", Plain() == 0, $"({Plain()} plain: {string.Join(" ", All<ListViewItem>(List).Where(i => i.IsVisible && i.DataContext is FileEntry { ThumbPx: 0 }).Select(i => $"{((FileEntry)i.DataContext).Name}@{i.TransformToAncestor(List).Transform(new Point()).Y:0}"))} view {List.ActualHeight:0})");
            SetSort("Name", false); Settle();
            check("E thumbnails after re-sorting", Plain() == 0, $"({Plain()} plain)");
            Search.Text = "img1"; Settle();
            check("E thumbnails after filtering", Plain() == 0, $"({Plain()} plain)");
            Search.Text = ""; SetSort("Name", true); SetViewMode("Details"); SelfTest.Pump(300);
        });

        Part("F", () =>
        {
            var f = Dir("f"); File.WriteAllText(Path.Combine(f, "findme.txt"), "");
            Navigate(SearchTag + f + "?findme"); SelfTest.Until(() => _tab.Entries is { Count: 1 } && !_tab.Searching, 15000); SelfTest.Pump(500);
            SetSort("Size", false); SetViewMode("Tiles"); SelfTest.Pump(300); BindTab(); SelfTest.Pump(300);
            check("F search results keep the sort and view you chose", _sortKey == "Size" && !_sortAsc && _viewMode == "Tiles", $"({_sortKey} {(_sortAsc ? "up" : "down")} {_viewMode})");
            Navigate(Places.BinTag); SelfTest.Until(() => !_tab.Loading, 20000); SelfTest.Pump(500);
            SetSort("Date modified", false); BindTab(); SelfTest.Pump(300);
            check("F the Recycle Bin keeps the sort you chose", _sortKey == "Date modified" && !_sortAsc, $"({_sortKey} {(_sortAsc ? "up" : "down")})");
            _settings.Folders.Remove(ViewKey(Places.BinTag)); _settings.Folders.Remove(SearchTag); SetViewMode("Details");
        });

        Part("H", () =>
        {
            Go(root, 1);
            var node = Tree.Items.OfType<TreeViewItem>().First(n => (string)n.Tag == ThisPcTag); bool was = node.IsExpanded;
            var head = (UIElement)node.Header;
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = PreviewMouseDownEvent, Source = head };
            typeof(MouseButtonEventArgs).GetProperty("ClickCount")!.GetSetMethod(true)!.Invoke(args, new object[] { 2 });
            head.RaiseEvent(args);
            if (!args.Handled) { args.RoutedEvent = MouseDownEvent; head.RaiseEvent(args); }
            SelfTest.Pump(300);
            check("H double-click on a sidebar entry expands / collapses it", node.IsExpanded != was, $"(expanded {was} -> {node.IsExpanded}, press handled {args.Handled})");
            _qItem = null; node.IsExpanded = was;
        });

        Part("I", () =>
        {
            var i_ = Dir("i"); for (int i = 0; i < 300; i++) File.WriteAllText(Path.Combine(i_, $"r{i:000}.txt"), "");
            Go(i_, 300);
            foreach (var mode in new[] { "Details", "Icons" })
            {
                SetViewMode(mode, 96); SelfTest.Pump(700); List.UnselectAll(); FindScroll(List)?.ScrollToTop(); SelfTest.Pump(300);
                var far = E("r250.txt"); List.SelectedItem = far; SelfTest.Pump(100); RenameSelection(); SelfTest.Pump(900);
                var box = All<TextBox>(List).FirstOrDefault(t => t.DataContext == far && t.IsVisible);
                check($"I F2 on a file scrolled out of view shows the name box ({mode})", box != null && far.IsRenaming, $"(box {(box != null ? "shown" : "missing")}, renaming {far.IsRenaming})");
                foreach (var x in _tab.Entries!) x.IsRenaming = false;
            }
            SetViewMode("Details");
        });
    }
}
