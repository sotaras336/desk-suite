using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace DeskDrawer;

/// On a phone: rename and new folder, the sidebar following it in and out, and (switched on in Settings) opening it when it is plugged in.
public partial class MainWindow
{
    // ---------- rename and new folder ----------

    /// The device itself only holds its storages: nothing is made there, and a storage keeps its name.
    private static bool PhoneFolder(string? path) => Mtp.Is(path) && Mtp.Parent(path!) != null;
    private static bool PhoneStorage(string path) => Mtp.Parent(path) is not { } up || Mtp.Parent(up) == null;

    /// A phone folder's rows. Runs on a background thread; throws the sentence to show.
    private static List<FileEntry> PhoneRows(string path, bool showHidden)
    {
        var list = new List<FileEntry>();
        foreach (var it in Mtp.Read(path))
        {
            bool dot = it.Name.StartsWith('.'); if (dot && !showHidden) continue;
            list.Add(new FileEntry(path + "\\" + it.Name, it.Name, it.IsDir, it.Size, it.Modified, dot));
        }
        list.Sort(Compare);
        return list;
    }

    /// Reads the phone folder again and changes only the rows that differ, so nothing blinks and the list stays where it was.
    private void PhoneRefresh(TabState tab, string? select, Action<FileEntry>? then = null)
    {
        if (!Mtp.Is(tab.Current) || tab.Loading) return;
        string path = tab.Current!; bool hidden = _settings.ShowHidden; var cts = tab.Cts;
        var read = Task.Run(() => PhoneRows(path, hidden));
        read.ContinueWith(_ => Dispatcher.BeginInvoke(() => Land(false)));

        void Land(bool waited)
        {
            if (tab.Cts != cts || tab.Current != path || tab.Loading || tab.Entries == null || tab.View == null) return;
            // not under a name being typed or a selection box: the merge rebuilds the rows, which selects the whole name again and the next key replaces it
            if (tab == _tab && (_mqActive || tab.Entries.Any(x => x.IsRenaming))) { Task.Delay(300).ContinueWith(_ => Dispatcher.BeginInvoke(() => Land(true))); return; }
            if (waited) { PhoneRefresh(tab, null); return; }   // read again (this list is old by now), and the selection stays where the person put it
            if (!read.IsCompletedSuccessfully) { LoadTab(tab); return; }   // the phone is gone: the full load says so
            // a row whose own rename is still on its way keeps showing the new name
            var pending = tab.Entries.Where(x => x.Name != Mtp.Leaf(x.FullPath)).ToDictionary(x => x.FullPath, x => x.Name, StringComparer.Ordinal);
            foreach (var f in read.Result) if (pending.TryGetValue(f.FullPath, out var shown)) f.ShowAs(shown);
            if (select != null) tab.SelectAfterLoad.Add(select);
            MergeListing(tab, read.Result);
            // the name box of a new folder opens only while nothing else is being typed
            if (then != null && tab == _tab && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.TextBox && tab.Entries.FirstOrDefault(x => x.FullPath == select) is { } made) then(made);
        }
    }

    private int _phoneBusy;   // renames and new folders still on their way: their undo step isn't there yet, so Ctrl+Z would take back the one before

    private void CommitPhoneRename(FileEntry en, string name)
    {
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { JobWindow.Warn(this, "A name can't contain any of these characters:\n\\ / : * ? \" < > |"); return; }
        var tab = _tabs.FirstOrDefault(t => t.Entries?.Contains(en) == true) ?? _tab; string from = en.FullPath, old = en.Name, to = Mtp.Parent(from)! + "\\" + name; var h = Hwnd;
        en.ShowAs(name);   // the new name stays on screen while the phone works; put back if it refuses
        _phoneBusy++; var job = Jobs.Start();   // counted before we return: a window closing right after waits for the phone
        Task.Run(() => { using (job) return RenameAndFollow(from, name, h); }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            _phoneBusy--;
            if (t.Result is { } error) { en.ShowAs(old); JobWindow.Warn(this, error); return; }
            PushUndo("rename", owner => RenameAndFollow(to, old, owner) is not { } why || Refuse(why));
            PhoneRefresh(tab, to);
        }));
    }

    /// Renames on the phone and points the open copies at the new name before any save can run. Null = done, else why not.
    private static string? RenameAndFollow(string from, string name, IntPtr owner)
    {
        lock (ShellOps.PhoneLock)
        {
            var why = ShellOps.RenameOnPhone(from, name, owner);
            if (why == null) PhoneEdit.Moved(from, Mtp.Parent(from)! + "\\" + name);
            return why;
        }
    }

    private void NewFolderOnPhone()
    {
        var tab = _tab; string dir = tab.Current!; var h = Hwnd;
        if (!PhoneFolder(dir)) { Flash("Open a storage on the phone first"); return; }
        Flash("Making the folder on the phone…");
        _phoneBusy++;
        Task.Run(() => { using var job = Jobs.Start(); return ShellOps.NewFolderOnPhone(dir, h); }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            _phoneBusy--;
            var (path, error) = t.Result;
            if (error != null) { JobWindow.Warn(this, error); return; }
            // undo takes the folder away only while it is still empty: a phone has no Recycle Bin
            PushUndo("new folder", owner => Mtp.Read(path!).Count > 0 ? Refuse("The new folder isn't empty any more, so it stays") : ShellOps.Delete(new[] { path! }, owner, permanent: true, alreadyAsked: true));
            PhoneRefresh(tab, path!, BeginRename);
        }));
    }

    // ---------- a phone plugged in or pulled out ----------

    private static readonly Guid PhoneInterface = new("6AC27878-A6FA-4155-BA85-F98F491D4F33");   // GUID_DEVINTERFACE_WPD
    internal Func<List<string>> PhoneList = Mtp.Devices;   // the self-test stands in for the phones
    private IntPtr _phoneNote;
    private bool _openPhones;
    private int _phoneLook;   // the newest notice's looks replace an older one's
    private readonly Dictionary<string, CancellationTokenSource> _phones = new(StringComparer.OrdinalIgnoreCase);
    internal Func<string, string?> PhoneReady = Mtp.ReadyDevice;   // the self-test stands in for a phone
    internal Func<bool> FullScreen = () => SHQueryUserNotificationState(out int s) == 0 && (s is 2 or 3 or 4 || s == 0 && FrontCoversScreen());   // a game or a presentation

    internal bool WatchesPhones => _openPhones && _phoneNote != IntPtr.Zero;

    /// Windows tells a window about phones only if it asks. Every window does: its sidebar lists them.
    private void HearPhones()
    {
        var filter = new DevBroadcastInterface { Size = Marshal.SizeOf<DevBroadcastInterface>(), DeviceType = 5 /*DBT_DEVTYP_DEVICEINTERFACE*/, Class = PhoneInterface };
        _phoneNote = RegisterDeviceNotificationW(Hwnd, ref filter, 0 /*window handle*/);
        Closed += (_, _) => { UnregisterDeviceNotification(_phoneNote); _phoneLook++; };
    }

    /// The switch: whether a phone that arrives also opens.
    internal void WatchPhones(bool on)
    {
        _openPhones = on;
        if (on) return;
        foreach (var c in _phones.Values) c.Cancel();
        _phones.Clear();
    }

    /// The phones under This PC, in step with what is plugged in. A phone can be listed (or dropped) a moment after Windows says so: after a notice, several looks.
    private async void SyncTreePhones(bool noticed)
    {
        int mine = ++_phoneLook;
        foreach (int wait in noticed ? new[] { 0, 500, 1000, 2000, 4000, 8000 } : new[] { 0 })
        {
            await Task.Delay(wait);
            if (mine != _phoneLook) return;
            var list = PhoneList;
            List<string> now; try { now = await Task.Run(list); } catch { continue; }
            if (mine != _phoneLook) return;
            ShowPhones(now.Distinct().ToList(), noticed);
        }
    }

    /// Only rows that came or went change, so the sidebar doesn't blink or jump.
    private void ShowPhones(List<string> names, bool noticed)
    {
        if (_pc == null) return;
        var rows = _pc.Items.OfType<System.Windows.Controls.TreeViewItem>().Where(n => Mtp.Is(n.Tag as string)).ToList();
        var gone = rows.Where(n => !names.Contains(((string)n.Tag)[Mtp.Tag.Length..])).ToList();
        var added = names.Where(d => !rows.Any(n => (string)n.Tag == Mtp.Tag + d)).ToList();
        if (gone.Count + added.Count == 0) return;
        foreach (var n in gone) { n.IsSelected = false; _pc.Items.Remove(n); }   // removing a selected row would select This PC and take the tab there
        foreach (var d in added) _pc.Items.Add(Node(d, Mtp.Tag + d, "", lazy: false));
        if (!noticed) return;
        // a tab on a phone that went or came is read again: it says the phone is gone, or shows it again
        var changed = gone.Select(n => (string)n.Tag).Concat(added.Select(d => Mtp.Tag + d)).ToList();
        foreach (var t in _tabs) if (t.Current is { } c && changed.Any(r => c == r || c.StartsWith(r + "\\", StringComparison.Ordinal))) LoadTab(t);
        RereadDrives();   // the This PC page has a card for each phone
    }

    /// The switch, applied: this window watches, and Windows' own AutoPlay steps aside (or comes back).
    private void ApplyPhoneSetting(bool keepChanged = false)
    {
        bool on = _settings.OpenPhone && _settings.KeepReady;
        if (!App.Resident)   // the kept-ready copy is the one that watches. It must hear about "Keep ready" too, or its next save puts the old value back
        {
            var sets = new List<string> { "--set OpenPhone=" + (_settings.OpenPhone ? "1" : "0") };
            if (keepChanged) sets.Insert(0, "--set KeepReady=" + (_settings.KeepReady ? "1" : "0"));
            Instance.HandOff(sets); return;
        }
        WatchPhones(on);
        if (!Settings.NoSave) try { PhoneAutoPlay.Set(on); } catch { }
    }

    /// WM_DEVICECHANGE for a phone interface: arrived (0x8000) or removed (0x8004).
    private void PhoneDevice(IntPtr l, bool arrived)
    {
        if (l == IntPtr.Zero || Marshal.ReadInt32(l, 4) != 5) return;
        SyncTreePhones(noticed: true);
        if (!_openPhones) return;
        string path = Marshal.PtrToStringUni(l + 28) ?? "";
        if (!path.StartsWith(@"\\?\usb#", StringComparison.OrdinalIgnoreCase)) return;   // USB disks show up as this kind of device too
        if (!arrived) { if (_phones.Remove(path, out var gone)) gone.Cancel(); return; }
        if (_phones.ContainsKey(path)) return;   // already opened or being waited for
        var cts = _phones[path] = new CancellationTokenSource();
        _ = WaitForPhone(path, cts.Token);
    }

    /// A phone shows nothing until it is unlocked and allowed: it opens once its storage can be read, for up to two minutes.
    private async Task WaitForPhone(string path, CancellationToken stop)
    {
        for (int i = 0; i < 120 && !stop.IsCancellationRequested; i++)
        {
            string? name = null; try { name = await Task.Run(() => PhoneReady(path)); } catch { }
            if (stop.IsCancellationRequested) return;
            if (name != null)
            {
                if (!Settings.NoSave) try { PhoneAutoPlay.Set(true); } catch { }   // a phone Windows has only just met
                ShowPhone(name); return;
            }
            await Task.Delay(1000);
        }
    }

    private void ShowPhone(string name)
    {
        if (FullScreen()) return;
        string root = Mtp.Tag + name;
        var open = _tabs.FirstOrDefault(t => t.Current is { } c && (c == root || c.StartsWith(root + "\\", StringComparison.Ordinal)));
        if (IsVisible && open != null) { Activate(open); LoadTab(open); OpenFromOutside(new List<string>()); }   // already open: that tab comes forward
        else OpenFromOutside(new List<string> { root });
    }

    /// Some Windows builds answer 0, which means nothing: then a window in front that covers its whole screen counts.
    private static bool FrontCoversScreen()
    {
        IntPtr h = GetForegroundWindow(); if (h == IntPtr.Zero) return false;
        var kind = new System.Text.StringBuilder(64); GetClassNameW(h, kind, kind.Capacity);
        if (kind.ToString() is "Progman" or "WorkerW") return false;   // the desktop
        if (IsZoomed(h) && (GetWindowLongW(h, -16 /*GWL_STYLE*/) & 0x00C00000 /*WS_CAPTION*/) == 0x00C00000) return false;   // an ordinary maximised window
        var m = new ScreenInfo { Size = Marshal.SizeOf<ScreenInfo>() };
        return GetWindowRect(h, out var r) && GetMonitorInfoW(MonitorFromWindow(h, 2), ref m) && r.L <= m.All.L && r.T <= m.All.T && r.R >= m.All.R && r.B >= m.All.B;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Edges { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct ScreenInfo { public int Size; public Edges All, Work; public int Flags; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Edges r);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref ScreenInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastInterface { public int Size, DeviceType, Reserved; public Guid Class; public short Name; }

    [DllImport("user32.dll")] private static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, ref DevBroadcastInterface filter, uint flags);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
