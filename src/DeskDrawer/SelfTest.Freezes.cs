using System.IO;
using System.Windows.Threading;

namespace DeskDrawer;

/// Part of --selftest: the things that used to make the window wait, and what happens to a cut and to a phone file that was edited.
public static partial class SelfTest
{
    internal static void FreezeTest(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "dd-freeze-" + Guid.NewGuid().ToString("N")[..8]);
        bool keep = Settings.NoSave; Settings.NoSave = true; MainWindow? w = null;
        try
        {
            string many = Path.Combine(root, "many"); for (int i = 0; i < 5000; i++) Directory.CreateDirectory(Path.Combine(many, "folder " + i));
            ShellOps.Silent = true; Theme.Load(Settings.Load().Theme); Theme.Apply();
            w = new MainWindow { Left = -32000, Top = 0, ShowInTaskbar = false, ShowActivated = false, WindowState = System.Windows.WindowState.Normal };
            w.Show(); Until(() => w.IsLoaded, 5000); Pump(1500);
            w.FreezeSelfTest(root, many, check, Until, Pump);
        }
        catch (Exception ex) { check("freezes: no exception", false, ex.ToString()); }
        finally { try { w?.Close(); } catch { } Settings.NoSave = keep; try { Directory.Delete(root, true); } catch { } }
    }
}

public partial class MainWindow
{
    internal void FreezeSelfTest(string root, string many, Action<string, bool, string> check, Func<Func<bool>, int, bool> until, Action<int> pump)
    {
        for (int run = 1; run <= 3; run++)
        {
            _lastMenu = null; var sw = System.Diagnostics.Stopwatch.StartNew();
            ShowSubfolders(Crumbs, many); long blocked = sw.ElapsedMilliseconds;
            until(() => _lastMenu is { IsOpen: true, Items.Count: >= 300 }, 10000); Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); long shown = sw.ElapsedMilliseconds;   // laid out and drawn
            check($"path-bar arrow, 5,000 folders, run {run}: 300 rows", blocked < 100 && _lastMenu!.Items.Count == 300, $"(click handler {blocked} ms, rows on screen {shown} ms)");
            _lastMenu!.IsOpen = false; pump(300);
        }

        // ---- Home: a pinned disk that does not answer ----
        {
            var pins = new List<(string Name, string Path)> { ("root", root), ("asleep", @"Q:\gone\Music"), ("disk", @"Q:\") };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rows = PinRows(pins, p => { if (p != root) Thread.Sleep(5000); return new FileEntry(new DirectoryInfo(p)); }, 500);
            check("Home: a pin that does not answer gets a plain row and holds nothing up", sw.ElapsedMilliseconds < 2000 && rows.Select(r => r.Name).SequenceEqual(new[] { Path.GetFileName(root), "Music", @"Q:\" }) && rows.All(r => r.IsDir && !r.IsHidden), $"({sw.ElapsedMilliseconds} ms: {string.Join(", ", rows.Select(r => r.Name))})");
        }

        // ---- what really landed ----
        {
            string s = Path.Combine(root, "s"), d = Path.Combine(root, "d"); Directory.CreateDirectory(s); Directory.CreateDirectory(d);
            string F(string dir, string name, string text) { var p = Path.Combine(dir, name); File.WriteAllText(p, text); return p; }
            var fresh = (F(s, "new", "1"), F(d, "new", "1"), true);
            var skipped = (F(s, "skip", "mine"), F(d, "skip", "theirs, longer"), false);
            var replaced = (F(s, "rep", "same"), F(d, "rep", "same"), false); File.SetLastWriteTimeUtc(replaced.Item2, File.GetLastWriteTimeUtc(replaced.Item1));
            var missing = (F(s, "miss", "1"), Path.Combine(d, "miss"), true);
            var copy = NotLanded(new[] { fresh, skipped, replaced, missing }, move: false);
            check("copy count: new and replaced count, skipped and missing do not", copy.SequenceEqual(new[] { skipped.Item1, missing.Item1 }), string.Join(", ", copy.Select(Path.GetFileName)));
            var moved = NotLanded(new[] { (Path.Combine(s, "moved away"), Path.Combine(d, "moved away"), true), skipped }, move: true);
            check("move count: what is still where it was was not moved", moved.SequenceEqual(new[] { skipped.Item1 }), "");

            // shell work hands back when the WORK is done, on threads that are kept (ending one can hang behind a stuck add-in)
            {
                var threads = new HashSet<int>(); int ran = 0; var all = Task.Run(() => { for (int i = 0; i < 100; i++) ShellOps.RunSta(() => { threads.Add(Environment.CurrentManagedThreadId); ran++; }); });
                check("shell work: 100 in a row all come back, on the same thread", all.Wait(10000) && ran == 100 && threads.Count <= 3, $"{ran} ran on {threads.Count} threads");
            }

            // many real copies and moves in a row: each one reports back, nothing is left half moved
            {
                string from = Path.Combine(s, "many from"), to = Path.Combine(d, "many to"), back = Path.Combine(d, "many back"); foreach (var made in new[] { from, to, back }) Directory.CreateDirectory(made);
                var files = Enumerable.Range(0, 40).Select(i => F(from, "m" + i, "file " + i)).ToList(); int ok = 0, wrong = 0;
                var all = Task.Run(() => { for (int i = 0; i < 40; i++) { if (ShellOps.Copy(new[] { files[i] }, to, IntPtr.Zero)) ok++; if (ShellOps.Move(new[] { Path.Combine(to, "m" + i) }, back, IntPtr.Zero)) ok++; } });
                bool finished = all.Wait(60000);
                for (int i = 0; i < 40; i++) if (!File.Exists(files[i]) || File.Exists(Path.Combine(to, "m" + i)) || !File.Exists(Path.Combine(back, "m" + i)) || File.ReadAllText(Path.Combine(back, "m" + i)) != "file " + i) wrong++;
                using var me = System.Diagnostics.Process.GetCurrentProcess();
                check("shell work: 40 copies and 40 moves all report back and every file is where it belongs", finished && ok == 80 && wrong == 0, $"{ok} of 80 reported, {wrong} files wrong, {me.Threads.Count} threads");
            }

            // a real cut and paste: stopped (a file is missing) keeps the cut, finished clears it
            string a = F(s, "a.txt", "a"), gone = Path.Combine(s, "not there.txt");
            ShellOps.SetClipboard(new[] { a, gone }, cut: true); Paste(d); until(() => Status.Text != "Working…", 8000); pump(600);
            var c = ShellOps.ReadClipboard();
            check("cut then paste that fails keeps the cut", File.Exists(a) && c is { Cut: true } x && x.Paths.Contains(a), Status.Text);
            ShellOps.SetClipboard(new[] { a }, cut: true); Paste(d); until(() => File.Exists(Path.Combine(d, "a.txt")) && ShellOps.ReadClipboard() == null, 8000); pump(300);
            check("cut then paste that works clears the clipboard", !File.Exists(a) && File.Exists(Path.Combine(d, "a.txt")) && ShellOps.ReadClipboard() == null, Status.Text);

            // another program has the clipboard open just as the move ends: the cut still goes once it lets go
            string h = F(s, "held.txt", "h"); ShellOps.SetClipboard(new[] { h }, cut: true); Paste(d); ShellOps.HeldUntil = Environment.TickCount64 + 700;
            until(() => Environment.TickCount64 > ShellOps.HeldUntil && ShellOps.ReadClipboard() == null, 8000); pump(300);
            check("clipboard held by another program during a paste: the cut is cleared once it lets go", !File.Exists(h) && ShellOps.ReadClipboard() == null, Status.Text);
            // something copied while the files were still moving stays
            string late = F(s, "late.txt", "l"); ShellOps.SetClipboard(new[] { late }, cut: true); Paste(d); ShellOps.SetClipboard(new[] { a }, cut: false);
            until(() => File.Exists(Path.Combine(d, "late.txt")), 8000); pump(600);
            check("copied during a move: stays on the clipboard", ShellOps.ReadClipboard() is { Cut: false } k && k.Paths.Contains(a), Status.Text);
        }

        // ---- a phone file that is edited (a folder stands in for the phone) ----
        {
            string temp = Path.Combine(root, "temp"), dir = Path.Combine(temp, "1"), phone = Path.Combine(root, "phone"); Directory.CreateDirectory(dir); Directory.CreateDirectory(phone);
            string copy = Path.Combine(dir, "note.txt"), original = Path.Combine(phone, "note.txt"); File.WriteAllText(copy, "old"); File.WriteAllText(original, "old");
            int sends = 0; bool fail = false; var said = new List<string?>();
            using var edit = new PhoneEdit(copy, () => { sends++; if (fail) return "unplugged"; return ShellOps.CopyReplace(copy, phone, IntPtr.Zero) ? null : ShellOps.LastError; }, said.Add, 400);
            for (int i = 1; i <= 5; i++) { File.AppendAllText(copy, "+" + i); pump(100); }
            until(() => said.Count == 1, 5000); pump(800);
            check("phone edit: five quick saves go back once, over the original", sends == 1 && said[0] == null && File.ReadAllText(original) == "old+1+2+3+4+5", $"({sends} sends)");
            string tmp = Path.Combine(dir, "~tmp"); File.WriteAllText(tmp, "saved through a rename"); File.Move(tmp, copy, true);
            until(() => said.Count == 2, 5000);
            check("phone edit: a save through a temporary file and rename goes back too", File.ReadAllText(original) == "saved through a rename", $"({sends} sends)");
            fail = true; File.AppendAllText(copy, " unsent"); until(() => said.Count == 3, 5000);
            check("phone edit: a failed send is said", said.Count == 3 && said[2] == "unplugged", "");
            string clean = Path.Combine(temp, "2"); Directory.CreateDirectory(clean); File.WriteAllText(Path.Combine(clean, "x.txt"), "x");
            Directory.CreateDirectory(Path.Combine(temp, "3"));
            foreach (var p in new[] { dir, clean }) Directory.SetCreationTimeUtc(p, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(Path.Combine(clean, "x.txt"), DateTime.UtcNow.AddDays(-30)); File.SetLastWriteTimeUtc(copy, DateTime.UtcNow);
            PhoneEdit.CleanOld(temp);
            check("phone copies: old ones are removed, recent ones and unsent changes stay", !Directory.Exists(clean) && File.Exists(copy) && Directory.Exists(Path.Combine(temp, "3")), "");
        }
    }
}
