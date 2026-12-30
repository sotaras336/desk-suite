using System.IO;

namespace DeskDrawer;

/// Part of --selftest: phone edits that fail or outlive the app, Ctrl+Z where there is no Recycle Bin, closing during a copy, restoring from the bin,
/// a second paste of a cut, and "keep both". Only files made here are touched, in the temporary folder and (for restore) the bin.
public static partial class SelfTest
{
    internal static void FileBinTest(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "dd-filebin-" + Guid.NewGuid().ToString("N")[..8]);
        bool keep = Settings.NoSave; Settings.NoSave = true; MainWindow? w = null;
        try
        {
            Directory.CreateDirectory(root); ShellOps.Silent = true; Theme.Load(Settings.Load().Theme); Theme.Apply();
            w = new MainWindow { Left = -32000, Top = 0, ShowInTaskbar = false, ShowActivated = false, WindowState = System.Windows.WindowState.Normal };
            w.Show(); Until(() => w.IsLoaded, 5000); Pump(1500);
            w.FileBinSelfTest(root, check, Until, Pump);
        }
        catch (Exception ex) { check("file/bin: no exception", false, ex.ToString()); }
        finally { try { w?.Close(); } catch { } Settings.NoSave = keep; try { Directory.Delete(root, true); } catch { } }
    }
}

public partial class MainWindow
{
    internal void FileBinSelfTest(string root, Action<string, bool, string> check, Func<Func<bool>, int, bool> until, Action<int> pump)
    {
        string F(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); return path; }

        string Read(string path) { try { return File.ReadAllText(path); } catch { return ""; } }   // still being written

        // ---- a phone save that fails is put in front of you, and is still there after a restart ----
        {
            string temp = Path.Combine(root, "phone edits"), dir = Path.Combine(temp, "1"), copy = F(Path.Combine(dir, "note.txt"), "old");
            string gone = Path.Combine(root, "phone", "note.txt");   // the "phone" folder isn't there: every send fails
            var edit = WatchPhoneCopy(gone, copy, IntPtr.Zero);
            File.WriteAllText(copy, "edited"); until(() => PhoneNotices.ContainsKey(copy), 10000); pump(3500);
            check("phone save fails: a window stays up on top without taking the keyboard", PhoneNotices.TryGetValue(copy, out var n) && n.IsVisible && n.Topmost && !n.ShowActivated && !n.IsActive, "");
            check("phone save fails: the edit and the phone's earlier version are both kept", edit.Unsent && File.ReadAllText(Path.Combine(dir, "original", "note.txt")) == "old", "");

            edit.Dispose(); lock (PhoneEdits) PhoneEdits.Remove(edit); ClosePhoneNotice(copy);   // "the app was closed"
            var known = PhoneEdit.Known(temp);
            ResumePhoneEdits(known); pump(300);
            check("phone edit after a restart: found again and said, not sent by itself", known.Count == 1 && PhoneNotices.ContainsKey(copy) && !File.Exists(gone), $"({known.Count} known)");
            F(gone, "old");   // "the phone is back"
            PhoneEdit again; lock (PhoneEdits) again = PhoneEdits.First(e => e.Copy == copy);
            ClosePhoneNotice(copy); Task.Run(again.Check); until(() => Read(gone) == "edited", 8000); pump(1500);
            check("phone edit after a restart: Send now puts it on the phone", Read(gone) == "edited" && !again.Unsent && PhoneNotices.Count == 0, "");

            string other = F(Path.Combine(temp, "2", "keeps-time.txt"), "a"); File.WriteAllText(Path.Combine(temp, "2.sent"), "not this"); File.WriteAllText(Path.Combine(temp, "2.phone"), gone.Replace("note", "keeps-time"));
            File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-30));
            again.Dispose(); lock (PhoneEdits) PhoneEdits.Remove(again);
            foreach (var d in Directory.GetDirectories(temp)) Directory.SetCreationTimeUtc(d, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-4)); File.WriteAllText(dir + ".sent", Sig(copy)!);   // sent, and old
            PhoneEdit.CleanOld(temp);
            check("phone copies: a sent old one goes, an unsent one stays even with an old time", !Directory.Exists(dir) && !File.Exists(dir + ".phone") && File.Exists(other), "");
        }

        // ---- Ctrl+Z where there is no Recycle Bin asks first ----
        {
            string mine = F(Path.Combine(root, "undo", "mine.txt"), "mine"), net = @"\\localhost\" + root[0] + "$" + Path.Combine(root, "undo", "net")[2..];
            Directory.CreateDirectory(net);
            var asked = new List<string>(); bool yes = false; AskStub = what => { asked.Add(what); return yes; };
            string landed = Path.Combine(net, "mine.txt");
            void Done() { until(() => Status.Text != "Working…", 60000); pump(500); }
            Transfer(new[] { mine }, net, move: false, sameFolder: false); until(() => _undo.Count > 0 && _undo[^1].Label.StartsWith("copy"), 60000);
            Undo(); pump(500);
            check("Ctrl+Z of a copy to a network folder asks, and No keeps the file", asked.Count == 1 && File.Exists(landed) && _undo.Count > 0 && _undo[^1].Label.StartsWith("copy"), Status.Text);
            File.Delete(landed); _undo.Clear(); pump(300);
            Transfer(new[] { mine }, net, move: false, sameFolder: false); until(() => _undo.Count > 0 && _undo[^1].Label.StartsWith("copy"), 60000);
            yes = true; Undo(); Done();
            check("Ctrl+Z of a copy to a network folder: Yes removes the copy, not the original", asked.Count == 2 && !File.Exists(landed) && File.Exists(mine), Status.Text);
            string empty = ShellOps.NewFolder(net); UndoNew(empty); Undo(); Done();
            check("Ctrl+Z of an empty new folder there: no question", asked.Count == 2 && !Directory.Exists(empty), Status.Text);
            string full = ShellOps.NewFolder(net); F(Path.Combine(full, "work.txt"), "typed since"); UndoNew(full); yes = false; Undo(); pump(500);
            check("Ctrl+Z of a new folder with something in it there: asks", asked.Count == 3 && Directory.Exists(full), "");
            AskStub = null;
        }

        // ---- closing during a copy ----
        {
            var job = Jobs.Start();
            check("a busy copy is visible to Setup", Jobs.Busy && Jobs.IsBusy(Environment.ProcessId), "");
            bool ran = false; Jobs.WhenIdle(() => ran = true); pump(200);
            bool waited = !ran; job.Dispose(); job.Dispose(); until(() => ran, 3000);
            check("waiting for the copy: runs once it ends, not before", waited && ran && !Jobs.Busy && !Jobs.IsBusy(Environment.ProcessId), "");

            bool closed = false; var second = new MainWindow { Left = -32000, Top = 0, ShowInTaskbar = false, ShowActivated = false };
            second.Closed += (_, _) => closed = true; second.Show(); pump(800);
            var others = System.Windows.Application.Current.Windows.OfType<MainWindow>().Count(x => x != second);
            job = Jobs.Start(); second.Close(); pump(300);
            // with another window open the process lives on, so it may simply close
            check("close during a copy: the last window hides instead of ending the program", others > 0 ? closed : !closed && !second.IsVisible, $"({others} other windows)");
            job.Dispose(); until(() => closed, 3000);
            check("close during a copy: it closes when the copy is done", closed, "");
        }

        // ---- a cut is moved once ----
        {
            var paths = new[] { Path.Combine(root, "cut", "a"), Path.Combine(root, "cut", "b") };
            var first = ClaimMove(paths); var second = ClaimMove(paths); first?.Dispose(); var later = ClaimMove(paths);
            check("a second paste of the same cut is refused while it moves, allowed afterwards", first != null && second == null && later != null, ""); later?.Dispose();
        }

        // ---- keep both ----
        {
            string s = Path.Combine(root, "kb", "s"), d = Path.Combine(root, "kb", "d");
            string a = F(Path.Combine(s, "k.txt"), "mine"), b = F(Path.Combine(d, "k.txt"), "theirs, longer");
            var before = FilesIn(d); ShellOps.Copy(new[] { a }, d, IntPtr.Zero, keepBothOnCollision: true);
            var appeared = FilesIn(d).Except(before).ToList();
            check("keep both: counted as copied, not skipped", NotLanded(new[] { (a, b, false) }, false, appeared).Count == 0, string.Join(", ", appeared.Select(Path.GetFileName)));
            check("a real skip is still counted as skipped", NotLanded(new[] { (a, b, false) }, false, new List<string>()).Count == 1, "");
        }

        // ---- restore from the Recycle Bin ----
        {
            string dir = Path.Combine(root, "bin"); var files = Enumerable.Range(0, 5).Select(i => F(Path.Combine(dir, $"dd-selftest-{i}.txt"), "x")).ToList();
            ShellOps.Delete(files, IntPtr.Zero);
            var keys = Places.BinItems().Where(r => r.From.Equals(dir, StringComparison.OrdinalIgnoreCase)).Select(r => r.Key).ToList();
            int n = Places.Restore(keys.Append(Places.BinTag + @"C:\$Recycle.Bin\no-such-item"));
            check("restore: says how many really came back", keys.Count == 5 && n == 5 && files.All(File.Exists), $"({keys.Count} in the bin, {n} restored)");
            ShellOps.Delete(files, IntPtr.Zero);
            bool back = ShellOps.RestoreFromRecycleBin(files);
            check("Ctrl+Z of a delete puts them all back", back && files.All(File.Exists), ShellOps.LastError ?? "");
            ShellOps.Delete(files, IntPtr.Zero);
            keys = Places.BinItems().Where(r => r.From.Equals(dir, StringComparison.OrdinalIgnoreCase)).Select(r => r.Key).ToList();
            var records = keys.Select(k => k[Places.BinTag.Length..]).Select(r => Path.Combine(Path.GetDirectoryName(r)!, "$I" + Path.GetFileName(r)[2..])).ToList();
            bool recorded = records.All(File.Exists);
            bool deleted = ShellOps.Delete(keys, IntPtr.Zero, permanent: true, alreadyAsked: true);
            check("delete forever from the bin: the bin's records go too", recorded && !records.Any(File.Exists), $"({records.Count(File.Exists)} left)");
            var last = File.ReadLines(Path.Combine(Settings.Folder, "deletes.log")).Last();
            check("delete: a line in deletes.log", last.Contains("for good") && last.Contains("done") && last.Contains("dd-selftest-"), last);
            check("delete forever from the bin: all of them, in one reading of it", deleted && !Places.BinItems().Any(r => r.From.Equals(dir, StringComparison.OrdinalIgnoreCase)), $"({keys.Count})");
        }
    }
}
