using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskDrawer;

/// A file on a phone is opened from a copy on this PC. The copy is watched, and what an app saves into it goes back over the phone's own file.
/// Beside each copy's folder, ".sent" says what the phone already has and ".phone" where it belongs; "original" inside holds the file as the phone had it.
/// Changes the phone never got are kept, found again at the next start, and said in a window that stays until it is answered.
public partial class MainWindow
{
    private static readonly List<PhoneEdit> PhoneEdits = new();
    /// One "not saved" window per copy.
    internal static readonly Dictionary<string, Window> PhoneNotices = new(StringComparer.OrdinalIgnoreCase);

    private PhoneEdit WatchPhoneCopy(string phonePath, string copy, IntPtr owner, bool resume = false)
    {
        string dir = Path.GetDirectoryName(copy)!, name = Path.GetFileName(copy);
        if (!resume)
            try
            {
                File.WriteAllText(dir + ".phone", phonePath);
                Directory.CreateDirectory(Path.Combine(dir, "original")); File.Copy(copy, Path.Combine(dir, "original", name), true);   // a replace that dies half way on the phone must not take the only copy
            }
            catch { }
        PhoneEdit? edit = null;
        edit = new PhoneEdit(copy, () => { lock (ShellOps.PhoneLock) return SendToPhone(copy, PhoneEdit.Target(dir) ?? phonePath, owner); }, error => Dispatcher.BeginInvoke(() =>
        {
            if (error == null) { ClosePhoneNotice(copy); Flash($"Saved “{name}” back to the phone"); }
            else { Flash($"Couldn't save “{name}” back to the phone: {error}"); PhoneNotice(edit!, error); }
        }), resume: resume);
        lock (PhoneEdits) PhoneEdits.Add(edit);
        return edit;
    }

    /// Null when the phone really has the new file, else why not. The copy engine saying "fine" is not proof on a phone, so the file is looked at afterwards.
    internal static string? SendToPhone(string copy, string phonePath, IntPtr owner)
    {
        string dir = Mtp.Is(phonePath) ? Mtp.Parent(phonePath)! : Path.GetDirectoryName(phonePath)!;   // a plain folder stands in for the phone in the self-test
        string name = Mtp.Is(phonePath) ? Mtp.Leaf(phonePath) : Path.GetFileName(phonePath), from = copy;
        if (name != Path.GetFileName(copy))   // renamed on the phone since it was opened: sent under its new name
        {
            from = Path.Combine(Path.GetDirectoryName(copy)!, "send", name);
            try { Directory.CreateDirectory(Path.GetDirectoryName(from)!); File.Copy(copy, from, true); } catch (Exception ex) { return ex.Message; }
        }
        if (!ShellOps.CopyReplace(from, dir, owner)) return ShellOps.LastError ?? "it was stopped";
        long? there = Mtp.Is(dir) ? Mtp.Read(dir).FirstOrDefault(i => !i.IsDir && i.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Size
            : File.Exists(Path.Combine(dir, name)) ? new FileInfo(Path.Combine(dir, name)).Length : null;
        return there == null ? "the file isn't on the phone afterwards" : there != 0 && there != new FileInfo(copy).Length ? "the phone's file has the wrong size afterwards" : null;   // 0 = a phone that doesn't say
    }

    /// Copies left from an earlier run (or handed over by a window that is closing): watched again, and what never reached the phone is said.
    internal void ResumePhoneEdits(IEnumerable<(string Dir, string PhonePath)> known)
    {
        foreach (var (dir, phonePath) in known)
        {
            string copy = Path.Combine(dir, Mtp.Leaf(phonePath));
            lock (PhoneEdits) if (!File.Exists(copy) || PhoneEdits.Any(e => e.Copy.Equals(copy, StringComparison.OrdinalIgnoreCase))) continue;
            var edit = WatchPhoneCopy(phonePath, copy, IntPtr.Zero, resume: true);
            if (edit.Unsent) PhoneNotice(edit, "It was changed on this PC and hasn't been sent yet.");   // never sent by itself: the phone's file may be newer by now
        }
    }

    /// At the start of the kept-ready window: tidy the old copies, then pick up the rest.
    internal void ResumePhoneEdits() => Task.Run(() => { PhoneEdit.CleanOld(); return PhoneEdit.Known(); })
        .ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.BeginInvoke(() => ResumePhoneEdits(t.Result)); });

    /// A second window that is closing ends its process and its watchers with it: the kept-ready one takes them over.
    private static void HandOverPhoneEdits()
    {
        List<string> list; lock (PhoneEdits) list = PhoneEdits.Select(e => "--phone " + Path.GetDirectoryName(e.Copy)).ToList();
        if (list.Count > 0) Instance.HandOff(list);
    }

    private static void ClosePhoneNotice(string copy) { if (PhoneNotices.Remove(copy, out var w)) w.Close(); }

    /// Stays on top until answered, and never takes the keyboard: the person is typing in the app that just saved.
    private void PhoneNotice(PhoneEdit edit, string why)
    {
        ClosePhoneNotice(edit.Copy);
        string name = Path.GetFileName(edit.Copy);
        var w = new Window
        {
            Title = "Not saved to your phone", Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };
        w.SetResourceReference(Window.BackgroundProperty, "MenuBg");
        w.SourceInitialized += (_, _) => { int dark = Theme.IsLight ? 0 : 1; Native.DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(w).Handle, 20, ref dark, 4); };
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        TextBlock Line(string text, double size, string brush, double top)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush); panel.Children.Add(t); return t;
        }
        Line($"“{name}” is not saved on your phone", 16, "Fg", 0).FontWeight = FontWeights.SemiBold;
        Line(why, 13, "Fg", 6);
        Line("Your changes are kept on this PC. Check the phone is plugged in, unlocked and in File transfer mode.", 13, "FgDim", 6);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        void Add(string text, double width, Action click)
        {
            var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("Tool"), Width = width, FontFamily = w.FontFamily, FontSize = 13, Margin = new Thickness(8, 0, 0, 0), Focusable = true };
            b.SetResourceReference(Control.BackgroundProperty, "Card"); b.Click += (_, _) => click(); buttons.Children.Add(b);
        }
        Add("Stop reminding", 120, () => { try { File.Delete(Path.GetDirectoryName(edit.Copy) + ".phone"); } catch { } ClosePhoneNotice(edit.Copy); });   // the files stay
        Add("Show the file", 110, () => { try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{edit.Copy}\""); } catch { } });
        Add("Send now", 100, () => { ClosePhoneNotice(edit.Copy); Task.Run(edit.Check); });
        panel.Children.Add(buttons); w.Content = panel;
        int above = PhoneNotices.Count;   // the self-test keeps it off screen
        w.SizeChanged += (_, _) => { var a = SystemParameters.WorkArea; w.Left = Settings.NoSave ? -32000 : a.Right - w.ActualWidth - 16; w.Top = Math.Max(a.Top, a.Bottom - (above + 1) * (w.ActualHeight + 12)); };
        w.Closed += (_, _) => { if (PhoneNotices.GetValueOrDefault(edit.Copy) == w) PhoneNotices.Remove(edit.Copy); };
        PhoneNotices[edit.Copy] = w; w.Show();
    }

    internal sealed class PhoneEdit : IDisposable
    {
        private readonly string _copy, _mark; private readonly Func<string?> _send; private readonly Action<string?> _said; private readonly int _quiet;
        private readonly FileSystemWatcher _watch; private readonly Timer _wait; private readonly object _one = new();

        /// send = put the copy back (null = done, else why not). resume: the ".sent" file from before still says what the phone has.
        public PhoneEdit(string copy, Func<string?> send, Action<string?> said, int quietMs = 2500, bool resume = false)
        {
            _copy = copy; _send = send; _said = said; _quiet = quietMs; _mark = Path.GetDirectoryName(copy) + ".sent";
            if (!resume) File.WriteAllText(_mark, Sig(copy) ?? "");
            _wait = new Timer(_ => Check());
            _watch = new FileSystemWatcher(Path.GetDirectoryName(copy)!) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            _watch.Changed += Touched; _watch.Created += Touched; _watch.Renamed += Touched;   // apps often save through a temporary file and a rename
            _watch.EnableRaisingEvents = true;
        }

        internal string Copy => _copy;

        /// The phone file a copy belongs to now, when it is not the one it was opened from.
        internal static string? Target(string dir) => Read(dir + ".now");

        /// A phone file or folder was renamed: the copies that came from under it follow.
        internal static void Moved(string from, string to, string? root = null)
        {
            foreach (var (dir, phonePath) in Known(root))
            {
                string at = Target(dir) ?? phonePath;
                if (at == from || at.StartsWith(from + "\\", StringComparison.Ordinal)) try { File.WriteAllText(dir + ".now", to + at[from.Length..]); } catch { }
            }
        }
        internal bool Unsent => Sig(_copy) is { } sig && Read(_mark) != sig;
        private static string? Read(string path) { try { return File.ReadAllText(path); } catch { return null; } }

        private void Touched(object s, FileSystemEventArgs e) => Later();
        private void Later() { try { _wait.Change(_quiet, Timeout.Infinite); } catch (ObjectDisposedException) { } }

        /// Sends the copy if the phone doesn't have it yet.
        internal void Check()
        {
            lock (_one)
            {
                string? sig = Sig(_copy);
                if (sig == null || Read(_mark) == sig) return;   // mid-rename, or nothing new
                try { using var _ = new FileStream(_copy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                catch { Later(); return; }   // still being written
                using var job = Jobs.Start();   // an update or a closing window waits for it
                string? error; try { error = _send(); } catch (Exception ex) { error = ex.Message; }
                if (error == null) try { File.WriteAllText(_mark, sig); } catch { }
                _said(error);
            }
        }

        public void Dispose() { _watch.Dispose(); _wait.Dispose(); }

        /// Not in the temporary folder: Windows' own clean-up empties that, unsent changes and all.
        internal static string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "phone edits");
        private static string OldRoot => Path.Combine(Path.GetTempPath(), "DeskDrawer phone");   // where copies lived up to 4.10
        private static bool _cleaned;
        public static void CleanOnce() { if (_cleaned || Settings.NoSave) return; _cleaned = true; Task.Run(() => { CleanOld(); CleanOld(OldRoot); }); }

        /// The copies that know which phone file they belong to.
        internal static List<(string Dir, string PhonePath)> Known(string? root = null)
        {
            var list = new List<(string, string)>();
            try { foreach (var d in Directory.GetDirectories(root ?? Root)) if (Read(d + ".phone") is { Length: > 0 } p) list.Add((d, p)); } catch { }
            return list;
        }

        /// Copies older than two days go, unless they hold changes the phone never got or are being watched.
        public static void CleanOld(string? root = null)
        {
            try
            {
                foreach (var d in new DirectoryInfo(root ?? Root).GetDirectories())
                    try
                    {
                        if (d.CreationTimeUtc > DateTime.UtcNow.AddDays(-2)) continue;
                        lock (PhoneEdits) if (PhoneEdits.Any(e => d.FullName.Equals(Path.GetDirectoryName(e.Copy), StringComparison.OrdinalIgnoreCase))) continue;
                        string mark = d.FullName + ".sent", where = d.FullName + ".phone"; string? sent = Read(mark);
                        bool unsent = d.GetFiles().Any(f => !f.Name.StartsWith('~') && (sent != null ? Sig(f.FullName) != sent && f.LastWriteTimeUtc > d.CreationTimeUtc : f.LastWriteTimeUtc > d.CreationTimeUtc.AddMinutes(1)));
                        if (Read(where) is { } p && new FileInfo(Path.Combine(d.FullName, Mtp.Leaf(p))) is { Exists: true } c && Sig(c.FullName) != sent) unsent = true;   // some apps keep the old time when saving
                        if (unsent) continue;
                        d.Delete(true); File.Delete(mark); File.Delete(where); File.Delete(d.FullName + ".now");
                    }
                    catch { }   // open in an app: next time
            }
            catch { }
        }
    }
}
