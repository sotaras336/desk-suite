using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DeskDrawer;

/// Part of --selftest: search filters (date, size, words inside files) and "What's filling my disk". Temp folders only; the window is off screen.
/// DD_SEARCHDISK_ONLY=1 runs just these; DD_SHOTS=&lt;folder&gt; saves pictures of the new views; DD_TIME=&lt;folder;folder&gt; times them on real folders (reads only).
public static partial class SelfTest
{
    private static void WritePdf(string file, string text)
    {
        var s = $"BT /F1 18 Tf 40 700 Td ({text}) Tj ET";
        string[] objs = { "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>", "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
            $"<</Length {s.Length}>>stream\n{s}\nendstream", "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>" };
        var o = new StringBuilder("%PDF-1.4\n"); var at = new List<int>();
        for (int i = 0; i < objs.Length; i++) { at.Add(o.Length); o.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
        int x = o.Length; o.Append($"xref\n0 {objs.Length + 1}\n0000000000 65535 f \n"); foreach (var a in at) o.Append($"{a:D10} 00000 n \n");
        o.Append($"trailer\n<</Size {objs.Length + 1}/Root 1 0 R>>\nstartxref\n{x}\n%%EOF\n");
        File.WriteAllText(file, o.ToString(), Encoding.ASCII);
    }

    private static void WriteZip(string file, params (string Name, string Xml)[] parts)
    {
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (name, xml) in parts) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
    }

    /// A small DeskBar index of one folder's files.
    internal static void WriteFlatIndex(string file, string root, IEnumerable<string> names)
    {
        var low = new List<byte>(); var orig = new List<byte>(); var noff = new List<uint>(); var ooff = new List<uint>();
        foreach (var n in names) { noff.Add((uint)low.Count); ooff.Add((uint)orig.Count); low.AddRange(Encoding.UTF8.GetBytes(Matcher.Fold(n) + "\n")); orig.AddRange(Encoding.UTF8.GetBytes(n + "\n")); }
        byte[] roots = Encoding.UTF8.GetBytes(root + "\0"); uint c = (uint)noff.Count;
        using var w = new BinaryWriter(File.Create(file));
        ulong total = 56 + 4ul * (c + 1) * 2 + 4ul * c + c + (ulong)low.Count + (ulong)orig.Count + (ulong)roots.Length;
        w.Write(Encoding.ASCII.GetBytes("DB3IDX2\0")); w.Write(2u); w.Write(c); w.Write(1u); w.Write(0u);
        w.Write((ulong)low.Count); w.Write((ulong)orig.Count); w.Write((ulong)roots.Length); w.Write(total);
        foreach (var x in noff) w.Write(x); w.Write((uint)low.Count); foreach (var x in ooff) w.Write(x); w.Write((uint)orig.Count);
        for (uint i = 0; i < c; i++) w.Write(0x80000000u); w.Write(new byte[c]); w.Write(low.ToArray()); w.Write(orig.ToArray()); w.Write(roots);
    }

    internal static void SearchDiskTest(Action<string, bool, string> check)
    {
        if (Environment.GetEnvironmentVariable("DD_LOG") is { } log)   // each result at once: a test that hangs still says how far it got
        {
            var inner = check; check = (n, ok, x) => { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {(ok ? "PASS" : "FAIL")} {n}  {x}\r\n"); inner(n, ok, x); };
        }
        var today = DateTime.Today;
        var f = new SearchFilter("custom", new DateTime(2025, 1, 2), new DateTime(2025, 3, 4), 3, true);
        check("filters: travel in the search's path and come back the same", SearchFilter.Parse("search:C:\\x?a b" + f.Suffix) == f && SearchFilter.Parse("search:C:\\x?a") == new SearchFilter() && new SearchFilter().Suffix == "", "");
        var week = new SearchFilter("week").Range(new DateTime(2026, 12, 23)).From;
        check("filters: this week starts on Monday", week == new DateTime(2026, 12, 21), week.ToString("d"));
        check("filters: custom dates include both days", f with { Size = 0 } is var c && c.Matches(false, new DateTime(2025, 3, 4, 23, 0, 0), 0) && c.Matches(false, new DateTime(2025, 1, 2), 0) && !c.Matches(false, new DateTime(2025, 3, 5), 0) && !c.Matches(false, new DateTime(2025, 1, 1, 23, 0, 0), 0), "");
        var mid = new SearchFilter(Size: 3);
        check("filters: size ranges, and folders are left out of them", mid.Matches(false, today, 1 << 20) && !mid.Matches(false, today, (1 << 20) - 1) && !mid.Matches(false, today, 100L << 20) && !mid.Matches(true, today, 2 << 20), "");

        check("filters: only Windows' own places are left out of a whole-PC search, not folders of yours with those names",
            MainWindow.SystemPlace(@"C:\Windows") && MainWindow.SystemPlace(@"C:\Program Files") && MainWindow.SystemPlace(@"C:\Users\me\AppData") && !MainWindow.SystemPlace(@"C:\Users\me\Documents\Windows") && !MainWindow.SystemPlace(@"C:\Users\me\proj\AppData"), "");
        string root = Path.Combine(Path.GetTempPath(), "dd-sd-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string find = Path.Combine(root, "find"), deep = Path.Combine(find, "deep"); Directory.CreateDirectory(deep);
            string P(string n) => Path.Combine(find, n);
            File.WriteAllText(P("utf8.txt"), "Η Εργασία του Σωτήρη: zebra", new UTF8Encoding(false));
            File.WriteAllBytes(P("utf16.log"), Encoding.Unicode.GetBytes("the ZEBRA crossing"));
            File.WriteAllBytes(P("greek1253.txt"), CodePagesEncodingProvider.Instance.GetEncoding(1253)!.GetBytes("παλιό αρχείο: ζέβρα"));
            File.WriteAllBytes(P("binary.txt"), new byte[] { (byte)'z', (byte)'e', (byte)'b', (byte)'r', (byte)'a', 0, 1, 2, 3, 0, 9 });
            File.WriteAllText(Path.Combine(deep, "code.cs"), "// zebra stripes");
            const string w = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
            WriteZip(P("report.docx"), ("word/document.xml", $"<w:document {w}><w:body><w:p><w:r><w:t>ze</w:t></w:r><w:r><w:t>bra report</w:t></w:r></w:p></w:body></w:document>"));
            WriteZip(P("table.xlsx"), ("xl/sharedStrings.xml", "<sst><si><t>zebra sales</t></si></sst>"), ("xl/worksheets/sheet1.xml", "<worksheet><sheetData><row><c t=\"s\"><v>77</v></c><c><v>4242</v></c></row></sheetData></worksheet>"));
            WriteZip(P("talk.pptx"), ("ppt/slides/slide1.xml", "<p:sld xmlns:p=\"p\" xmlns:a=\"a\"><a:p><a:r><a:t>Zebra slide</a:t></a:r></a:p></p:sld>"));
            WritePdf(P("paper.pdf"), "A zebra in a pdf");
            File.WriteAllText(P("zebra photo.jpg"), "not text");
            File.WriteAllText(P("online.txt"), "zebra that lives in the cloud"); File.SetAttributes(P("online.txt"), FileAttributes.Offline);
            File.WriteAllText(P("nothing.txt"), "no animals here");

            var long1 = new string('a', 32 * 1024 - 3) + "zebra crossing " + new string('b', 40_000) + " ζέβρα";   // across the end of the first piece read
            File.WriteAllText(P("long.log"), long1, new UTF8Encoding(false));
            File.WriteAllBytes(P("longgreek.log"), CodePagesEncodingProvider.Instance.GetEncoding(1253)!.GetBytes(long1));   // only its end says it is not UTF-8
            bool Has(string file, string word) { var m = new Matcher(word); return FileText.Contains(file, new FileInfo(file).Length, m.Tokens, new bool[m.Tokens.Length], default) == true; }
            check("inside: UTF-8 Greek, ignoring case and accents", Has(P("utf8.txt"), "εργασια ΣΩΤΗΡΗ") && Has(P("utf8.txt"), "Zebra"), "");
            check("inside: UTF-16 without a mark", Has(P("utf16.log"), "zebra crossing"), "");
            check("inside: the old Greek code page", Has(P("greek1253.txt"), "ζεβρα αρχειο"), "");
            check("inside: a binary file under a text name has no words", !Has(P("binary.txt"), "zebra"), "");
            check("inside: Word (a word split across runs), Excel, PowerPoint", Has(P("report.docx"), "zebra report") && Has(P("table.xlsx"), "zebra 4242") && !Has(P("table.xlsx"), "77") && Has(P("talk.pptx"), "zebra slide"), "");
            check("inside: a word across two pieces of a long file, and a late sign of the old code page", Has(P("long.log"), "zebra crossing ζεβρα") && Has(P("longgreek.log"), "zebra ζεβρα"), "");
            check("inside: PDF through Windows' text filter", !FileText.Pdf.Available || Has(P("paper.pdf"), "zebra pdf"), FileText.Pdf.Available ? "filter found" : "NO PDF FILTER ON THIS PC");

            File.WriteAllBytes(P("broken.pdf"), Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj <</Type/Catalog/Pages 9 0 R>>"));
            var junk = new byte[200_000]; new Random(84).NextBytes(junk); File.WriteAllBytes(P("junk.pdf"), junk); File.WriteAllBytes(P("junk.docx"), junk);
            check("inside: damaged PDF and Word files are passed over", !Has(P("broken.pdf"), "zebra") && !Has(P("junk.pdf"), "zebra") && !Has(P("junk.docx"), "zebra"), "");
            foreach (var n in new[] { "broken.pdf", "junk.pdf", "junk.docx" }) File.Delete(P(n));

            // ---- disk space: the count itself ----
            string du = Path.Combine(root, "du"), big = Path.Combine(du, "big"), small = Path.Combine(du, "small"), nest = Path.Combine(big, "nest");
            Directory.CreateDirectory(nest); Directory.CreateDirectory(small);
            File.WriteAllBytes(Path.Combine(nest, "a.bin"), new byte[3_000_000]); File.WriteAllBytes(Path.Combine(big, "b.bin"), new byte[1_000_000]);
            File.WriteAllBytes(Path.Combine(small, "c.bin"), new byte[200_000]); File.WriteAllBytes(Path.Combine(du, "top.bin"), new byte[500_000]);
            File.WriteAllBytes(Path.Combine(du, "cloud.bin"), new byte[900_000]); File.SetAttributes(Path.Combine(du, "cloud.bin"), FileAttributes.Offline);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(du, "link")}\" \"{big}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
            var scan = new UsageScan(du); scan.Start(); Until(() => scan.Done, 10_000);
            check("disk space: totals, junction not followed, online-only counts as nothing", scan.Done && scan.Tree.Total == 4_700_000 && scan.Find(big)!.Total == 4_000_000 && scan.Find(nest)!.Total == 3_000_000 && scan.Find(Path.Combine(du, "link")) == null && scan.Online == 1, $"total {scan.Tree.Total} online {scan.Online}");
            File.Delete(Path.Combine(nest, "a.bin")); scan.Reconcile(scan.Find(nest)!, nest, default);
            Directory.Delete(small, true); scan.Reconcile(scan.Tree, du, default);
            check("disk space: after a delete the figures follow without counting again", scan.Tree.Total == 1_500_000, scan.Tree.Total.ToString());
            File.WriteAllBytes(Path.Combine(nest, "a.bin"), new byte[3_000_000]); Directory.CreateDirectory(small); File.WriteAllBytes(Path.Combine(small, "c.bin"), new byte[200_000]);
            scan.Reconcile(scan.Find(nest)!, nest, default); scan.Reconcile(scan.Tree, du, default);
            check("disk space: and after an undo brings them back", scan.Tree.Total == 4_700_000, scan.Tree.Total.ToString());

            var tree = new UsageNode("t", null); var turns = new UsageScan.Turns(tree);
            var one = tree.Take("a"); foreach (var n in new[] { "a1", "a2", "a3" }) turns.TryAdd((one.Take(n), n));
            turns.TryAdd((tree.Take("b"), "b"));
            var order = new List<string>(); while (turns.TryTake(out var taken)) order.Add(taken.Path);
            check("disk space: the folders on screen are counted in turn, not one after the other", order.SequenceEqual(new[] { "a3", "b", "a2", "a1" }) && turns.Count == 0, string.Join(" ", order));

            // ---- the real window, off screen ----
            File.WriteAllText(P("old zebra.txt"), "x"); File.SetLastWriteTime(P("old zebra.txt"), today.AddYears(-3));
            File.WriteAllBytes(P("large zebra.bin"), new byte[2 << 20]);
            bool keep = Settings.NoSave; Settings.NoSave = true; MainWindow? win = null;
            try
            {
                ShellOps.Silent = true;
                Theme.Load(Settings.Load().Theme); Theme.Apply();
                win = new MainWindow { Left = -32000, Top = 0, Width = 1180, Height = 640, ShowInTaskbar = false, ShowActivated = false, WindowState = WindowState.Normal };
                win.Show(); Until(() => win.IsLoaded, 5000); Pump(300);
                win.SearchDiskSelfTest(find, du, check);
            }
            catch (Exception ex) { check("search filters / disk space window: no exception", false, ex.ToString()); }
            finally { try { win?.Close(); } catch { } Settings.NoSave = keep; }
        }
        finally
        {
            try { File.SetAttributes(Path.Combine(root, "find", "online.txt"), FileAttributes.Normal); File.SetAttributes(Path.Combine(root, "du", "cloud.bin"), FileAttributes.Normal); } catch { }
            try { Directory.Delete(Path.Combine(root, "du", "link")); } catch { }   // the junction itself, not what it points at
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

public partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos")] private static extern bool SetPastScreen(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    internal void SearchDiskSelfTest(string find, string du, Action<string, bool, string> check)
    {
        string? shots = Environment.GetEnvironmentVariable("DD_SHOTS");
        void Shot(string name) { if (shots == null) return; Directory.CreateDirectory(shots); SelfTest.Pump(600); UpdateLayout(); Snapshot(Path.Combine(shots, name + ".png")); }
        bool Loaded() => SelfTest.Until(() => !_tab.Loading && !_tab.Searching && _tab.View != null, 20_000);
        List<string> Names() { SelfTest.Pump(100); return _tab.View!.Cast<FileEntry>().Select(e => e.Name).ToList(); }
        void Go(string path) { Navigate(path); Loaded(); SelfTest.Pump(350); }

        Go(find);
        check("filters: nothing new on an ordinary folder", FilterBar.Visibility == Visibility.Collapsed, FilterBar.Visibility.ToString());
        Search.Text = "zebra"; SelfTest.Pump(150);
        check("filters: they appear with words in the box", FilterBar.Visibility == Visibility.Visible && FilterBar.Children.Count == 3, $"{FilterBar.Visibility} {FilterBar.Children.Count}");
        Shot("1-filters-typing");
        SetFilter(new SearchFilter(Inside: true)); Loaded(); var got = Names();
        var want = new[] { "utf8.txt", "utf16.log", "code.cs", "report.docx", "table.xlsx", "talk.pptx", "zebra photo.jpg", "old zebra.txt", "large zebra.bin" }.Concat(FileText.Pdf.Available ? new[] { "paper.pdf" } : Array.Empty<string>()).ToList();
        check("filters: Inside files finds words in text, code and Office files, and in names", want.All(got.Contains) && !got.Contains("nothing.txt") && !got.Contains("binary.txt"), string.Join(", ", got));
        check("filters: an online-only file is not opened, and is said to be skipped", !got.Contains("online.txt") && _tab.SearchDetail.Contains("online-only"), _tab.SearchDetail);
        Shot("2-inside-results");
        Go(find);
        SetFilter(new SearchFilter(Size: 3)); Loaded(); got = Names();
        check("filters: a size alone, with an empty box", got.SequenceEqual(new[] { "large zebra.bin" }), string.Join(", ", got));
        SetFilter(new SearchFilter()); Loaded();
        check("filters: taking the last one off goes back to the folder", _tab.Current == find, _tab.Current ?? "");
        SetFilter(new SearchFilter("custom", null, DateTime.Today.AddYears(-1))); Loaded(); got = Names();
        check("filters: dates alone (custom range)", got.SequenceEqual(new[] { "old zebra.txt" }), string.Join(", ", got));
        check("filters: a custom range shows its two boxes", _from is { IsVisible: true } && _to is { IsVisible: true }, "");
        Shot("3-custom-date");
        SetFilter(new SearchFilter("today")); Loaded(); got = Names();
        check("filters: today leaves the old file out", got.Contains("utf8.txt") && !got.Contains("old zebra.txt"), string.Join(", ", got));
        GoBack(); Loaded();
        check("filters: changing a filter doesn't pile up history", _tab.Current == find, _tab.Current ?? "");

        // ---- Inside files with a date but no words, typing while nothing is found yet, the 20,000 cap with DeskBar's list ----
        SetFilter(new SearchFilter("today")); Loaded(); SetFilter(new SearchFilter("today", Inside: true)); Loaded(); got = Names();
        check("filters: Inside files with a date and no words keeps the date's results", got.Contains("utf8.txt") && !_tab.SearchTitle.StartsWith("Searching"), $"{got.Count} | {_tab.SearchTitle} | {_tab.SearchDetail}");
        Go(SearchTag + find + "?" + new SearchFilter(Inside: true).Suffix);
        check("filters: Inside files with nothing typed says so, not \"Searching\"", !_tab.SearchTitle.StartsWith("Searching") && _tab.SearchDetail != "Starting…", $"{_tab.SearchTitle} | {_tab.SearchDetail}");

        string many = Path.Combine(Path.GetDirectoryName(du)!, "many"), data = Path.Combine(Path.GetDirectoryName(du)!, "ix"); Directory.CreateDirectory(many); Directory.CreateDirectory(data);
        const int Lots = 20_600;
        for (int i = 0; i < Lots; i++) File.WriteAllText(Path.Combine(many, $"qzm {i:D5}.txt"), "nothing here");
        Go(many); Search.Text = "qzxvq"; SetFilter(new SearchFilter(Inside: true)); SelfTest.Pump(60);
        bool still = _tab.Searching; Search.Text = "ab"; Loaded(); SelfTest.Pump(350);
        check("filters: typing while nothing is found yet stops the search and keeps what you typed", still && Search.Text == "ab" && _tab.SearchTitle.StartsWith("Stopped"), $"was searching {still}, box \"{Search.Text}\", {_tab.SearchTitle}");
        Search.Text = "";

        string? was = Environment.GetEnvironmentVariable("DB3_DATA");
        try
        {
            SelfTest.WriteFlatIndex(Path.Combine(data, "fileindex.1.bin"), many, Enumerable.Range(0, Lots).Select(i => $"qzm {i:D5}.txt"));
            SharedIndex.Release(); Environment.SetEnvironmentVariable("DB3_DATA", data);
            Go(SearchTag + ThisPcTag + "?qzm" + new SearchFilter("year").Suffix);
            check("filters: more than 20,000 from DeskBar's list are cut at 20,000, and said so", _tab.UsedIndex && _tab.Entries!.Count <= MaxHits + 200 && _tab.SearchDetail.Contains("Showing the first"), $"index {_tab.UsedIndex}, {_tab.Entries?.Count} rows | {_tab.SearchDetail}");
        }
        finally { Environment.SetEnvironmentVariable("DB3_DATA", was); SharedIndex.Release(); }

        // ---- a real OneDrive folder whose files are all online only (DD_CLOUD): searched inside, none may arrive ----
        if (Environment.GetEnvironmentVariable("DD_CLOUD") is { Length: > 0 } cloud)
        {
            int Online() => new DirectoryInfo(cloud).GetFiles().Count(x => FileText.IsOnlineOnly(x.Attributes));
            int had = Online();
            Go(cloud); Search.Text = "qzxvq"; SetFilter(new SearchFilter(Inside: true)); Loaded(); SelfTest.Pump(3000);
            string said = _tab.SearchDetail;
            Go(cloud); SetFilter(new SearchFilter(Size: 2)); Loaded(); SelfTest.Pump(3000);   // results of real cloud files listed, with icons
            check("filters: a real OneDrive folder is searched without downloading anything", had > 0 && Online() == had && said.Contains("online-only"), $"online before {had}, after {Online()} | {said}");
        }

        // ---- a narrow window: no command button is cut off by the filters; a wide one keeps them all ----
        {
            double full = Width; var bar = CmdBar.Children.OfType<FrameworkElement>().ToList();
            Width = 820; Go(find); SetFilter(new SearchFilter("custom", DateTime.Today.AddYears(-10), DateTime.Today, 1)); Loaded(); SelfTest.Pump(200); UpdateLayout();
            double cut = bar.Where(b => b.IsVisible).Select(b => b.TranslatePoint(new Point(b.ActualWidth, 0), CmdBar).X - CmdBar.ActualWidth).DefaultIfEmpty(0).Max();
            check("filters: in a narrow window no button is cut off", cut <= 0.5 && bar[^1].IsVisible, $"over by {cut:0}, shown {bar.Count(b => b.IsVisible)} of {bar.Count}");
            Width = 1400; SelfTest.Pump(300); UpdateLayout();
            if (ActualWidth < 1399)
            {   // a small screen (GitHub's machine is 1024 wide) caps a window at its own width; SWP_NOSENDCHANGING (0x400) goes past that cap
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
                SetPastScreen(new System.Windows.Interop.WindowInteropHelper(this).Handle, IntPtr.Zero, 0, 0, (int)(1400 * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), 0x2 | 0x4 | 0x10 | 0x400);
                SelfTest.Pump(300); UpdateLayout();
            }
            { var row = (FrameworkElement)CmdBar.Parent; var any = new Size(double.PositiveInfinity, double.PositiveInfinity); FilterBar.Measure(any);
              check("DIAG widen", true, $"(Width {Width:0} actual {ActualWidth:0} state {WindowState} screen {SystemParameters.PrimaryScreenWidth:0} dpi {System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX} row {row.ActualWidth:0} row parent {(row.Parent as FrameworkElement)?.ActualWidth:0} root {(Content as FrameworkElement)?.ActualWidth:0} filters {FilterBar.DesiredSize.Width:0})");
              var vis = bar.Select(b => b.Visibility).ToList(); foreach (var b in bar) b.Visibility = Visibility.Visible; CmdBar.Measure(any);
              check("DIAG all buttons", true, $"(need {CmdBar.DesiredSize.Width:0} + filters {FilterBar.DesiredSize.Width:0}, row {row.ActualWidth:0})");
              for (int i = 0; i < bar.Count; i++) bar[i].Visibility = vis[i]; }
            check("filters: widening brings every button back", bar.All(b => b.IsVisible), $"{bar.Count(b => b.IsVisible)} of {bar.Count}");
            Width = full; Go(find);
            check("filters: leaving the search brings every button back", bar.All(b => b.IsVisible), $"{bar.Count(b => b.IsVisible)} of {bar.Count}");
        }

        // ---- pictures: narrow and light ----
        if (shots != null)
        {
            double wide = Width;
            foreach (var (w, name) in new[] { (1180.0, "wide"), (820.0, "narrow") })
            {
                Width = w; Go(find); SetFilter(new SearchFilter("custom", DateTime.Today.AddYears(-10), DateTime.Today, 1, true)); Search.Text = "zebra"; SetFilter(ActiveFilter); Loaded(); Shot("7-" + name);
            }
            Theme.Load("white"); Theme.Apply(); SelfTest.Pump(300); Shot("8-light"); Width = 700; Shot("9-small");
            Theme.Load(Settings.Load().Theme); Theme.Apply(); Width = wide;
        }

        // ---- disk space ----
        var menu = new MenuItem(); AddUsageItem(menu.Items, du);
        check("disk space: offered on a folder, not on Home", menu.Items.Count == 1 && ((MenuItem)menu.Items[0]!).Header is "What's filling this folder", menu.Items.Count.ToString());
        Go(UsageTag + du); got = Names();
            var tail = _tab.View!.Cast<FileEntry>().Last(); double score = tail.Score; bool before = OutOfOrder(_tab.View);
            tail.Score = double.MaxValue; bool after = OutOfOrder(_tab.View); tail.Score = score;
            check("disk space: the rows are only rebuilt when one is out of place", !before && after, $"{before} {after}");
        check("disk space: biggest first", got.Take(3).SequenceEqual(new[] { "big", "top.bin", "small" }), string.Join(", ", got));
        var first = _tab.View!.Cast<FileEntry>().First();
        check("disk space: size and share on the row", first.Size == 4_000_000 && Math.Abs(first.Share - 4_000_000 / 4_700_000.0) < 0.001, $"{first.Size} {first.Share:0.000}");
        check("disk space: share column in, date and type out; banner says the total", _grid.Columns.Count == 5 && _grid.Columns[1].Width == 0 && SearchBar.Visibility == Visibility.Visible && SearchTitle.Text.Contains("filling"), SearchTitle.Text);
        Shot("4-disk-space");
        SetSelected(List, new[] { first }); OpenSelected(); Loaded(); got = Names();
        check("disk space: opening a folder goes deeper, without counting again", _tab.Current == UsageTag + Path.Combine(du, "big") && got.First() == "nest" && _tab.Usage!.Root == du, _tab.Current ?? "");
        Shot("5-disk-space-deeper");
        GoUp(); Loaded();
        check("disk space: Up goes back out", _tab.Current == UsageTag + du, _tab.Current ?? "");
        File.Delete(Path.Combine(du, "top.bin")); ReloadAfterOp(_tab); Loaded(); got = Names();
        check("disk space: a deleted item leaves the list and the total", !got.Contains("top.bin") && _tab.Usage!.Tree.Total == 4_200_000, _tab.Usage!.Tree.Total.ToString());
        Go(find);
        check("disk space: leaving puts the ordinary columns back", _grid.Columns.Count == 4 && _grid.Columns[1].Width > 0 && _grid.Columns[2].Width > 0 && SearchBar.Visibility == Visibility.Collapsed, $"{_grid.Columns.Count} {_grid.Columns[1].Width}");

        // ---- timings on real folders: reading only ----
        foreach (var dir in (Environment.GetEnvironmentVariable("DD_TIME") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            // the longest the window thread went without answering while the work ran
            long worst = 0, last = Environment.TickCount64; var beat = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
            beat.Tick += (_, _) => { long now = Environment.TickCount64; worst = Math.Max(worst, now - last); last = now; }; beat.Start();
            void Time(string what, Action start, int limit)
            {
                worst = 0; last = Environment.TickCount64; var sw = System.Diagnostics.Stopwatch.StartNew(); long firstRow = -1; start();
                SelfTest.Until(() => { if (firstRow < 0 && _tab.View is { Count: > 0 }) firstRow = sw.ElapsedMilliseconds; return !_tab.Loading && !_tab.Searching && _tab.View != null; }, limit);
                SelfTest.Pump(100);
                check($"time: {what} in {dir}", true, $"first rows {firstRow} ms, done {sw.ElapsedMilliseconds} ms{(_tab.Searching ? " (still running, stopped)" : "")}, window's longest pause {worst} ms, rows {_tab.View?.Count} | {_tab.SearchDetail}");
                _tab.SearchStop?.Cancel(); SelfTest.Pump(300);
            }
            Time("This year", () => { Navigate(dir); Loaded(); SetFilter(new SearchFilter("year")); }, 90_000);
            Time("Inside files \"invoice\"", () => { Navigate(dir); Loaded(); Search.Text = "invoice"; SetFilter(new SearchFilter(Inside: true)); }, 90_000);
            Time("What's filling it", () => { Navigate(dir); Loaded(); Navigate(UsageTag + dir); }, 180_000);
            Shot("6-real-" + Path.GetFileName(dir.TrimEnd('\\')).Replace(":", ""));
            beat.Stop();
        }
    }
}
