using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DeskDrawer;

/// "Eject" for a drive: what the tray's Safely Remove does. Explorer offers none for a USB hard disk (it calls itself a fixed disk), so we ask Windows ourselves.
static class Eject
{
    /// A USB or other unpluggable disk, a stick, a card or a disc. Never the Windows drive, never a network drive.
    public static bool Can(string root)
    {
        if (root.Length != 3 || root[1] != ':' || string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)) return false;
        if (Hotplug(root) is not var (media, device) || !(media || device)) return false;
        bool disc = false; try { disc = new DriveInfo(root).DriveType == DriveType.CDRom; } catch { }
        return disc || Target(root) != null;   // no disk behind the letter: a virtual drive (Google Drive), nothing to eject
    }

    /// Every drive letter on the same physical disk: ejecting one takes them all.
    public static List<string> SameDisk(string root)
    {
        var mine = Number(Volume(root));
        var list = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable).Select(d => d.Name).Where(n => mine != null && Number(Volume(n)) == mine).ToList();
        if (!list.Contains(root, StringComparer.OrdinalIgnoreCase)) list.Add(root);
        return list;
    }

    /// Null when it is safe to unplug, otherwise what to tell the user. Blocks for a moment: not for the UI thread.
    public static string? Run(string root)
    {
        string name = root.TrimEnd('\\');
        string busy = $"Windows can't eject {name} yet because something is still using it.\n\nClose any files or programs that are using the drive, then try again.";
        if (Hotplug(root) is not var (_, device)) return $"{name} is not there any more.";
        bool disc = false; try { disc = new DriveInfo(root).DriveType == DriveType.CDRom; } catch { }
        if (disc || !device) return EjectMedia(root) ? null : busy;   // a disc or a card in a built-in reader: the drive stays, what is in it comes out
        if (Target(root) is not { } node) return $"Windows did not say which device {name} is, so it was not ejected.";
        var since = DateTime.UtcNow;
        for (int attempt = 0; ; attempt++)
        {
            var who = new StringBuilder(260);
            if (CM_Request_Device_EjectW(node, out int veto, who, who.Capacity, 0) == 0 && veto == 0) return null;
            if (attempt == 3) return Blockers(since) is { Count: > 0 } apps ? $"Windows can't eject {name} because {string.Join(" and ", apps)} is still using it.\n\nClose it, then try again." : busy;
            Thread.Sleep(500);   // a thumbnail or folder size of ours may still be finishing
        }
    }

    /// The programs Windows says stopped an ejection: it logs one event (Kernel-PnP 225) for each. "System" is left out: there is nothing to close.
    internal static List<string> Blockers(DateTime sinceUtc)
    {
        var names = new List<string>();
        try
        {
            using var log = new EventLogReader(new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=225 and TimeCreated[@SystemTime>='{sinceUtc:yyyy-MM-ddTHH:mm:ss.fff}Z']]]"));
            for (var e = log.ReadEvent(); e != null; e = log.ReadEvent())
                using (e)
                {
                    string app = Path.GetFileNameWithoutExtension(e.Properties[2].Value as string ?? "");   // ProcessId, name length, name
                    if (app.Length > 0 && app != "System" && !names.Contains(app)) names.Add(app);
                }
        }
        catch { }   // no answer from the log: the plain "something is using it" message
        return names;
    }

    /// The device to remove: the disk, or the USB device it sits in (the first of the two that Windows marks removable). Null if it cannot be found.
    internal static uint? Target(string root)
    {
        if (Number(Volume(root)) is not { } mine) return null;
        var disks = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref disks, null, 0) != 0) return null;
        var all = new char[len];
        if (CM_Get_Device_Interface_ListW(ref disks, null, all, len, 0) != 0) return null;
        foreach (var path in new string(all).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Number(path) != mine) continue;
            var key = new DevPropKey { Id = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 256 };   // DEVPKEY_Device_InstanceId
            var buf = new byte[1024]; int size = buf.Length;
            if (CM_Get_Device_Interface_PropertyW(path, ref key, out _, buf, ref size, 0) != 0) return null;
            if (CM_Locate_DevNodeW(out uint disk, Encoding.Unicode.GetString(buf, 0, size).TrimEnd('\0'), 0) != 0) return null;
            return CM_Get_Parent(out uint parent, disk, 0) == 0 && Removable(parent) ? parent : disk;
        }
        return null;
    }

    private static bool Removable(uint node) { int size = 4; return CM_Get_DevNode_Registry_PropertyW(node, 0x10 /* capabilities */, out _, out int caps, ref size, 0) == 0 && (caps & 4) != 0; }

    private static string Volume(string root) => @"\\.\" + root.TrimEnd('\\');

    private static (bool Media, bool Device)? Hotplug(string root)
    {
        using var h = Open(Volume(root), 0); var o = new byte[8];
        return !h.IsInvalid && DeviceIoControl(h, 0x2D0C14, IntPtr.Zero, 0, o, o.Length, out _, IntPtr.Zero) ? (o[4] != 0, o[6] != 0) : null;
    }

    private static (int Type, int Disk)? Number(string path)
    {
        using var h = Open(path, 0); var o = new byte[12];
        return !h.IsInvalid && DeviceIoControl(h, 0x2D1080, IntPtr.Zero, 0, o, o.Length, out _, IntPtr.Zero) ? (BitConverter.ToInt32(o, 0), BitConverter.ToInt32(o, 4)) : null;
    }

    private static bool EjectMedia(string root)
    {
        bool disc = false; try { disc = new DriveInfo(root).DriveType == DriveType.CDRom; } catch { }
        using var h = Open(Volume(root), disc ? 0x80000000 : 0xC0000000);
        var none = new byte[0];
        if (h.IsInvalid || !DeviceIoControl(h, 0x90018 /* lock */, IntPtr.Zero, 0, none, 0, out _, IntPtr.Zero)) return false;   // refused while any file on it is open
        DeviceIoControl(h, 0x90020 /* dismount */, IntPtr.Zero, 0, none, 0, out _, IntPtr.Zero);
        return DeviceIoControl(h, 0x2D4808 /* eject media */, IntPtr.Zero, 0, none, 0, out _, IntPtr.Zero);
    }

    private static SafeFileHandle Open(string path, uint access) => CreateFileW(path, access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)] private struct DevPropKey { public Guid Id; public uint Pid; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid cls, string? deviceId, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string? deviceId, [Out] char[] buffer, int len, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_PropertyW(string path, ref DevPropKey key, out uint type, [Out] byte[] buffer, ref int size, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint node, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_Registry_PropertyW(uint node, int property, out int type, out int value, ref int size, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Request_Device_EjectW(uint node, out int vetoType, StringBuilder vetoName, int len, int flags);
}
