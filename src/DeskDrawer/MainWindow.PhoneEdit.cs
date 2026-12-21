using System.IO;

namespace DeskDrawer;

/// A file on a phone is opened from a copy in the temporary folder. The copy is watched, and what an app saves into it goes back over the phone's own file.
public partial class MainWindow
{
    private static readonly List<PhoneEdit> PhoneEdits = new();

    private void WatchPhoneCopy(string phonePath, string copy, IntPtr owner)
    {
        string name = Path.GetFileName(copy);
        PhoneEdits.Add(new PhoneEdit(copy, () => ShellOps.CopyReplace(copy, Mtp.Parent(phonePath)!, owner) ? null : ShellOps.LastError ?? "it was stopped",
            error => Dispatcher.BeginInvoke(() => Flash(error == null ? $"Saved “{name}” back to the phone"
                : $"Couldn't save “{name}” back to the phone: {error}. Your changes are in {Path.GetDirectoryName(copy)}"))));
    }

    internal sealed class PhoneEdit : IDisposable
    {
        private readonly string _copy, _mark; private readonly Func<string?> _send; private readonly Action<string?> _said; private readonly int _quiet;
        private readonly FileSystemWatcher _watch; private readonly Timer _wait, _stop; private readonly object _one = new();

        /// send = put the copy back (null = done, else why not). The ".sent" file beside the copy's folder says what the phone already has.
        public PhoneEdit(string copy, Func<string?> send, Action<string?> said, int quietMs = 2500)
        {
            _copy = copy; _send = send; _said = said; _quiet = quietMs; _mark = Path.GetDirectoryName(copy) + ".sent";
            File.WriteAllText(_mark, Sig(copy) ?? "");
            _wait = new Timer(_ => Check()); _stop = new Timer(_ => Dispose(), null, TimeSpan.FromHours(12), Timeout.InfiniteTimeSpan);
            _watch = new FileSystemWatcher(Path.GetDirectoryName(copy)!) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            _watch.Changed += Touched; _watch.Created += Touched; _watch.Renamed += Touched;   // apps often save through a temporary file and a rename
            _watch.EnableRaisingEvents = true;
        }

        private void Touched(object s, FileSystemEventArgs e) => Later();
        private void Later() { try { _wait.Change(_quiet, Timeout.Infinite); } catch (ObjectDisposedException) { } }

        private void Check()
        {
            lock (_one)
            {
                string? sig = Sig(_copy);
                if (sig == null || (File.Exists(_mark) && File.ReadAllText(_mark) == sig)) return;   // mid-rename, or nothing new
                try { using var _ = new FileStream(_copy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                catch { Later(); return; }   // still being written
                string? error; try { error = _send(); } catch (Exception ex) { error = ex.Message; }
                if (error == null) try { File.WriteAllText(_mark, sig); } catch { }
                _said(error);
            }
        }

        public void Dispose() { _watch.Dispose(); _wait.Dispose(); _stop.Dispose(); }

        private static string Temp => Path.Combine(Path.GetTempPath(), "DeskDrawer phone");
        private static bool _cleaned;
        public static void CleanOnce() { if (_cleaned || Settings.NoSave) return; _cleaned = true; Task.Run(() => CleanOld()); }

        /// Copies older than two days go, unless they hold changes the phone never got.
        public static void CleanOld(string? root = null)
        {
            try
            {
                foreach (var d in new DirectoryInfo(root ?? Temp).GetDirectories())
                    try
                    {
                        if (d.CreationTimeUtc > DateTime.UtcNow.AddDays(-2)) continue;
                        string mark = d.FullName + ".sent"; string? sent = File.Exists(mark) ? File.ReadAllText(mark) : null;
                        bool unsent = d.GetFiles().Any(f => !f.Name.StartsWith('~') && (sent != null ? Sig(f.FullName) != sent && f.LastWriteTimeUtc > d.CreationTimeUtc : f.LastWriteTimeUtc > d.CreationTimeUtc.AddMinutes(1)));
                        if (unsent) continue;
                        d.Delete(true); File.Delete(mark);
                    }
                    catch { }   // open in an app: next time
            }
            catch { }
        }
    }
}
