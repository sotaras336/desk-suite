using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskDrawer;

/// Letting go of a drive that is being ejected from outside (DeskBar, Windows' tray). The folder watcher holds the drive open, and Windows then refuses the
/// eject ("DeskDrawer.exe stopped the removal", 10 Dec 21:34). Windows asks first, but only a program that registered a handle on that drive hears the question.
public partial class MainWindow
{
    private readonly Dictionary<string, (SafeFileHandle Handle, IntPtr Note)> _removal = new(StringComparer.OrdinalIgnoreCase);

    private void WatchForRemoval(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: 3 } root || _removal.ContainsKey(root) || Environment.SystemDirectory.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        var h = CreateFileW(root, 1 /*FILE_LIST_DIRECTORY*/, 7 /*share all*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0x02000000 /*BACKUP_SEMANTICS: a folder*/, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return; }
        var filter = new DevBroadcastHandle { Size = Marshal.SizeOf<DevBroadcastHandle>(), DeviceType = 6 /*DBT_DEVTYP_HANDLE*/, Handle = h.DangerousGetHandle() };
        var note = RegisterDeviceNotificationW(Hwnd, ref filter, 0 /*window handle*/);
        if (note == IntPtr.Zero) h.Dispose(); else _removal[root] = (h, note);
    }

    private void StopWatchingForRemoval(string root)
    {
        if (!_removal.Remove(root, out var r)) return;
        UnregisterDeviceNotification(r.Note); r.Handle.Dispose();
    }

    private void StopWatchingForRemoval() { foreach (var root in _removal.Keys.ToList()) StopWatchingForRemoval(root); }

    /// WM_DEVICECHANGE about one of our handles: the drive is about to be removed (0x8001), or has gone (0x8004). Tabs on it go to This PC, every handle is closed.
    private void DriveLeaving(IntPtr l)
    {
        if (l == IntPtr.Zero || Marshal.ReadInt32(l, 4) != 6) return;
        var note = Marshal.ReadIntPtr(l, (int)Marshal.OffsetOf<DevBroadcastHandle>(nameof(DevBroadcastHandle.Note)));
        if (_removal.FirstOrDefault(r => r.Value.Note == note).Key is not { } root) return;
        LeaveDrives(new List<string> { root });
        PropertiesWindow.StopUnder(root); FolderSizes.WaitUntilOff(root);   // leaving the tab only asks the size count to stop: answer Windows once it has
        StopWatchingForRemoval(root);
    }

    /// A card is ejected by locking its volume, not by asking about the drive: Windows tells handle holders with this event (GUID_IO_VOLUME_LOCK).
    private static bool VolumeLock(IntPtr l) => l != IntPtr.Zero && Marshal.ReadInt32(l, 4) == 6 && Marshal.PtrToStructure<DevBroadcastHandle>(l).Event == new Guid("50708874-c9af-11d1-8fef-00a0c9a06d32");

    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, IntPtr l);   // the UI test asks the question itself

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastHandle { public int Size, DeviceType, Reserved; public IntPtr Handle, Note; public Guid Event; public int NameOffset; public byte Data; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("user32.dll")] private static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, ref DevBroadcastHandle filter, uint flags);
    [DllImport("user32.dll")] private static extern bool UnregisterDeviceNotification(IntPtr note);
}
