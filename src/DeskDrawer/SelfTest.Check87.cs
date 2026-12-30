using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// "What's filling my disk": what the second look found (idea 87). Temporary folders only; the window is off screen.
    internal static void Check87Test(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "dd-check87-" + Guid.NewGuid().ToString("N")[..8]);
        bool keep = Settings.NoSave, silent = ShellOps.Silent; Settings.NoSave = true; MainWindow? win = null;
        try
        {
            Directory.CreateDirectory(root); ShellOps.Silent = true;
            Theme.Load(Settings.Load().Theme); Theme.Apply();
            win = new MainWindow { Left = -32000, Top = 0, Width = 1180, Height = 640, ShowInTaskbar = false, ShowActivated = false, WindowState = WindowState.Normal };
            win.Show(); Until(() => win.IsLoaded, 5000); Pump(300);
            win.Check87SelfTest(root, check);
        }
        catch (Exception ex) { check("check 87: no exception", false, ex.ToString()); }
        finally { try { win?.Close(); } catch { } Settings.NoSave = keep; ShellOps.Silent = silent; try { Directory.Delete(root, true); } catch { } }   // a junction is removed, not followed
    }
}

public partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string cmd, out int count);
    private static string[] CommandLineArgs(string cmd)
    {
        var p = CommandLineToArgvW(cmd, out int n);
        return Enumerable.Range(0, n).Select(i => System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(p, i * IntPtr.Size))!).ToArray();
    }

    internal void Check87SelfTest(string root, Action<string, bool, string> check)
    {
        bool Loaded() => SelfTest.Until(() => !_tab.Loading && _tab.View != null, 20_000);
        bool Counted() => SelfTest.Until(() => !_tab.Loading && _tab.View != null && _tab.Usage?.Done == true, 20_000);
        void Go(string p) { Navigate(p); Loaded(); SelfTest.Pump(500); }
        void Fresh() { Go(root); _tab.Usage?.Stop(); _tab.Usage = null; }
        string Make(params string[] parts) { var d = Path.Combine(parts.Prepend(root).ToArray()); Directory.CreateDirectory(d); return d; }
        void Put(string dir, string name, int bytes) => File.WriteAllBytes(Path.Combine(dir, name), new byte[bytes]);
        FileEntry Row(string name) => _tab.View!.Cast<FileEntry>().First(e => e.Name == name);
        void Step(string name, Action act) { try { act(); } catch (Exception ex) { check(name + ": no exception", false, ex.ToString()); } }
        UsageScan Scan(string dir) { var s = new UsageScan(dir); s.Start(); SelfTest.Until(() => s.Done, 20_000); Thread.Sleep(50); return s; }

        Step("1", () =>
        {
            Fresh(); Go(UsageTag + Path.Combine(root, "nope")); SelfTest.Pump(900);
            check("87.1 a folder that can't be listed doesn't stay on Counting", !SearchTitle.Text.StartsWith("Counting") && !_tab.Searching, SearchTitle.Text + " / searching " + _tab.Searching);
        });
        Step("2a", () =>
        {
            var j = Make("j"); Put(Make("j", "big"), "b.bin", 1_000_000);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(j, "link")}\" \"{Path.Combine(j, "big")}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
            Fresh(); Go(UsageTag + j); Counted(); var scan = _tab.Usage!;
            SetSelected(List, new[] { Row("link") }); OpenSelected(); Loaded(); SelfTest.Pump(500);
            check("87.2a opening a junction keeps the count", ReferenceEquals(_tab.Usage, scan) || _tab.Usage == null && scan.Done, _tab.Current + " / count of " + _tab.Usage?.Root);
            GoBack(); Loaded(); SelfTest.Pump(300);
            check("87.2a and Back shows it again without counting", ReferenceEquals(_tab.Usage, scan), "count of " + _tab.Usage?.Root);
        });
        Step("2b", () =>
        {
            var n = Make("n"); var deep = Make("n", "one", "two"); Put(deep, "x.bin", 300_000); Put(Path.Combine(n, "one"), "y.bin", 100_000);
            var scan = new UsageScan(n);   // nothing listed yet
            Fresh(); _tab.Usage = scan; Go(UsageTag + deep);
            check("87.2b a folder the count hasn't reached doesn't restart it", ReferenceEquals(_tab.Usage, scan) && !scan.Cts.IsCancellationRequested, "count of " + _tab.Usage?.Root);
            scan.Start(); SelfTest.Until(() => scan.Done, 20_000);
            check("87.2b and everything is counted once", scan.Done && scan.Tree.Total == 400_000 && scan.Find(deep)!.Total == 300_000 && scan.Tree.Dirs.Count == 1, $"total {scan.Tree.Total}, deep {scan.Find(deep)?.Total}, dirs {scan.Tree.Dirs.Count}");
        });
        Step("3", () =>
        {
            var d = Make("d"); Put(d, "keep.bin", 200_000); Put(d, "gone.bin", 500_000); var sub = Make("d", "sub"); Put(sub, "s.bin", 100_000);
            var walked = new ManualResetEventSlim(); var gate = new ManualResetEventSlim();
            var scan = new UsageScan(d) { Walked = () => { walked.Set(); gate.Wait(30_000); } };
            scan.Start(); walked.Wait(10_000);   // everything is read, the count is still "running"
            try
            {
                Fresh(); _tab.Usage = scan; Go(UsageTag + d);
                File.Delete(Path.Combine(d, "gone.bin")); Directory.Delete(sub, true); ReloadAfterOp(_tab); Loaded(); SelfTest.Pump(300);
            }
            finally { gate.Set(); }
            SelfTest.Until(() => scan.Done, 20_000); SelfTest.Pump(700);
            check("87.3 deleted while counting is not still in the total", scan.Done && scan.Tree.Total == 200_000 && SearchTitle.Text.Contains(FileEntry.FormatSize(200_000)), $"total {scan.Tree.Total} / {SearchTitle.Text}");
        });
        Step("4a", () =>
        {
            var m = Make("m"); var into = Make("m", "into"); Put(m, "x.bin", 400_000);
            var scan = Scan(m);
            File.Move(Path.Combine(m, "x.bin"), Path.Combine(into, "x.bin")); scan.Reconcile(scan.Tree, m, default);
            check("87.4a moving a file into a folder row keeps the total", scan.Tree.Total == 400_000 && scan.Find(into)!.Total == 400_000, $"total {scan.Tree.Total}, folder {scan.Find(into)?.Total}");
        });
        Step("4b", () =>
        {
            var c = Make("c"); var scan = Scan(c);
            for (int i = 0; i < 1500; i++) Put(Make("c", "new", "f" + i), "a", 1000);
            using var cut = new CancellationTokenSource(); bool over = false;
            var killer = Task.Run(() => { while (!Volatile.Read(ref over) && !(scan.Tree.Children().TryGetValue("new", out var nw) && Interlocked.Read(ref nw.Total) > 50_000)) Thread.Yield(); cut.Cancel(); });
            bool cancelled = false; try { scan.Reconcile(scan.Tree, c, cut.Token); } catch (OperationCanceledException) { cancelled = true; }
            Volatile.Write(ref over, true); killer.Wait();
            scan.Reconcile(scan.Tree, c, default);
            check("87.4b a re-read cut short is not left half counted", cancelled && scan.Tree.Total == 1_500_000, $"cancelled {cancelled}, total {scan.Tree.Total}");
        });
        Step("5", () =>
        {
            var b = Make("b"); var bin = Make("b", "$Recycle.Bin", "S-1-test"); Put(b, "x.bin", 400_000);
            var scan = Scan(b);
            File.Move(Path.Combine(b, "x.bin"), Path.Combine(bin, "$R1.bin")); scan.Reconcile(scan.Tree, b, default);   // what a recycle does to a drive
            check("87.5 a recycled file is still counted, in the bin", scan.Tree.Total == 400_000, $"total {scan.Tree.Total}");
        });
        Step("6", () =>
        {
            var f = Make("f"); var lower = Make("f", "a", "b"); Put(lower, "1.bin", 100_000);
            Fresh(); Go(UsageTag + f); Counted();
            Go(root); Put(lower, "2.bin", 200_000);
            void Choose(string path) { var menu = new MenuItem(); AddUsageItem(menu.Items, path); ((MenuItem)menu.Items[0]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            Choose(f); Counted(); SelfTest.Pump(300);
            check("87.6 choosing it again counts afresh", _tab.Usage!.Tree.Total == 300_000, $"total {_tab.Usage!.Tree.Total}");
            var scan = _tab.Usage; Choose(Path.Combine(f, "a")); Loaded(); SelfTest.Pump(300);
            check("87.6 and from inside the view it only goes deeper", ReferenceEquals(_tab.Usage, scan), "count of " + _tab.Usage?.Root);
        });
        Step("7", () =>
        {
            var e = Make("e"); Put(e, "x", 10);
            Fresh(); Go(UsageTag + e); Counted();
            LeaveDrives(new List<string> { root + "\\" }); SelfTest.Pump(300);
            check("87.7 ejecting the drive leaves its disk view", _tab.Current == ThisPcTag, _tab.Current ?? "");
        });
        Step("8", () =>
        {
            var s = Make("s"); Put(Make("s", "a", "b"), "x", 10);
            Fresh(); SetSplit(true);
            var peer = _partner!;
            bool There(string p) => SelfTest.Until(() => peer.Current == p && !peer.Loading && peer.View != null, 10_000);
            NavigateTab(peer, UsageTag + s, push: true); There(UsageTag + s); SelfTest.Pump(300);
            PeerOpen(peer.View!.Cast<FileEntry>().First(x => x.Name == "a")); SelfTest.Pump(500);
            check("87.8 other side: opening a folder goes deeper in the disk view", peer.Current == UsageTag + Path.Combine(s, "a"), peer.Current ?? "");
            bool up = PeerUpBtn.IsEnabled; PeerUp(); SelfTest.Pump(500);
            check("87.8 other side: Up works", up && peer.Current == UsageTag + s, $"{up} {peer.Current}");
            SetSplit(false);
        });
        Step("9", () =>
        {
            var p = Make("p"); Put(p, "x", 10);
        });
        Step("10", () =>
        {
            var g = Make("Έγγραφα του Σωτήρη"); Put(Make("Έγγραφα του Σωτήρη", "Φωτογραφίες από το καλοκαίρι στην Κύπρο"), "a.bin", 3_000_000);
            Put(Make("Έγγραφα του Σωτήρη", "Videos"), "b.bin", 1_200_000); Put(g, "σημειώσεις.txt", 40_000);
            string? shots = Environment.GetEnvironmentVariable("DD_SHOTS");
            void Look(string name)
            {
                SelfTest.Pump(700); UpdateLayout();
                double used = _grid.Columns.Sum(c => c.ActualWidth), room = List.ActualWidth;
                check("87.10 the share column fits: " + name, used <= room, $"columns {used:0}, list {room:0} ({string.Join("+", _grid.Columns.Select(c => c.ActualWidth.ToString("0")))})");
                if (shots != null) { Directory.CreateDirectory(shots); Snapshot(Path.Combine(shots, name + ".png")); }
            }
            string theme = Theme.FullId; double ownName = _grid.Columns[0].Width;
            Fresh(); Go(UsageTag + g); Counted();
            foreach (var (id, w) in new[] { ("black", 1440), ("white", 1440), ("white", 720), ("black", 640) }) { Theme.Load(id); Theme.Apply(); ApplyChrome(); Width = w; Look($"{id}-{w}"); }
            Width = 1180; SetSplit(true); Look("split-1180"); SetSplit(false);
            Go(g); check("87.10 and an ordinary folder keeps its own columns", _grid.Columns.Count == 4 && _grid.Columns[0].Width == ownName && _grid.Columns[1].Width > 0 && _grid.Columns[2].Width > 0, string.Join("+", _grid.Columns.Select(c => c.ActualWidth.ToString("0"))));
            Theme.Load(theme); Theme.Apply(); ApplyChrome();
        });
        Step("11", () =>
        {
            if (Environment.GetEnvironmentVariable("DD_CHECK87_MEM") is not { Length: > 0 } drive) return;   // reading only
            long before = GC.GetTotalMemory(true); var scan = new UsageScan(drive); scan.Start(); SelfTest.Until(() => scan.Done, 400_000);
            long after = GC.GetTotalMemory(true); int folders = 0;
            void Count(UsageNode n) { folders++; foreach (var d in n.Dirs) Count(d); }
            Count(scan.Tree);
            check("87.11 size of a finished count kept on the tab", true, $"{drive}: {(after - before) / 1048576.0:0.0} MB for {folders:N0} folders, {scan.Items:N0} items, {scan.Clock.Elapsed.TotalSeconds:0} s, done {scan.Done}");
        });
        Step("9b", () =>
        {
            foreach (var here in new[] { @"usage:C:\", @"C:\", @"usage:C:\Users\Ωμέγα x" })
            {
                var cmd = "x.exe " + NewWindowArgs(here, "--z"); var got = CommandLineArgs(cmd);
                check("87.9 Ctrl+N hands the folder on unchanged: " + here, got.Length == 4 && got[2] == here && got[3] == "--z", string.Join(" | ", got));
            }
        });
    }
}
