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
        if (disc || !device || IsCard(root))   // a disc or a card: the drive stays, what is in it comes out
        {
            var roots = SameDisk(root);
            if (!Release(roots, r => Lock(r, disc), Dismount, EjectMedia, () => Thread.Sleep(500))) return busy;
            foreach (var r in roots) CardSlots.Ejected(r);
            return null;
        }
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
        foreach (var d in DisksWithParents())
            if (d.Number == mine) return d.Parent != 0 && Removable(d.Parent) ? d.Parent : d.Disk;
        return null;
    }

    private static List<(string Path, (int Type, int Disk) Number, uint Disk, uint Parent)> DisksWithParents()
    {
        var found = new List<(string, (int, int), uint, uint)>();
        var disks = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref disks, null, 0) != 0) return found;
        var all = new char[len];
        if (CM_Get_Device_Interface_ListW(ref disks, null, all, len, 0) != 0) return found;
        foreach (var path in new string(all).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Number(path) is not { } number) continue;
            var key = new DevPropKey { Id = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 256 };   // DEVPKEY_Device_InstanceId
            var buf = new byte[1024]; int size = buf.Length;
            if (CM_Get_Device_Interface_PropertyW(path, ref key, out _, buf, ref size, 0) != 0) continue;
            if (CM_Locate_DevNodeW(out uint disk, Encoding.Unicode.GetString(buf, 0, size).TrimEnd('\0'), 0) != 0) continue;
            found.Add((path, number, disk, CM_Get_Parent(out uint parent, disk, 0) == 0 ? parent : 0));
        }
        return found;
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

    /// Microsoft's recipe (KB165721) for every volume of the card: all locked first, so a busy one leaves the card as it was (closing unlocks).
    /// The same order as DeskBar's CardRelease (eject.cpp). The self-test stands in for Windows.
    internal static bool Release(IReadOnlyList<string> roots, Func<string, IDisposable?> locked, Func<IDisposable, bool> dismount, Func<IDisposable, bool> eject, Action wait)
    {
        var held = new List<IDisposable>();
        try
        {
            foreach (var r in roots)
            {
                IDisposable? h = null;
                for (int tries = 0; tries < 10 && h == null; tries++) { if (tries > 0) wait(); h = locked(r); }   // a watcher or an indexer may still be letting go
                if (h == null) return false;
                held.Add(h);
            }
            return held.Count > 0 && held.All(dismount) && eject(held[0]);
        }
        finally { foreach (var h in held) h.Dispose(); }
    }

    private static IDisposable? Lock(string root, bool disc)
    {
        var h = Open(Volume(root), disc ? 0x80000000 : 0xC0000000);
        if (!h.IsInvalid && Control(h, 0x90018 /* lock: refused while any file on it is open */)) return h;
        h.Dispose(); return null;
    }

    private static bool Dismount(IDisposable h) { FlushFileBuffers((SafeFileHandle)h); return Control((SafeFileHandle)h, 0x90020); }   // writes out what is still in memory

    private static bool EjectMedia(IDisposable h)
    {
        var f = (SafeFileHandle)h;
        DeviceIoControl(f, 0x2D4804 /* allow removal */, new byte[1], 1, Array.Empty<byte>(), 0, out _, IntPtr.Zero);
        return Control(f, 0x2D4808 /* eject media */);
    }

    private static bool Control(SafeFileHandle h, uint code) => DeviceIoControl(h, code, IntPtr.Zero, 0, Array.Empty<byte>(), 0, out _, IntPtr.Zero);

    /// A card, from what Windows says, never from who made the reader: removable media that sits in a built-in slot (not on USB), or behind a USB device with
    /// more than one disk (slots), or with one that calls itself a reader. A one-slot reader that says neither looks exactly like a stick and is ejected like
    /// one (the whole device): safe either way. The same rule as DeskBar's MarkCards (bar.h).
    internal static bool IsCardReader(bool removableMedia, bool usb, int disksOnDevice, string names) =>
        removableMedia && (!usb || disksOnDevice > 1 || names.Contains("reader", StringComparison.OrdinalIgnoreCase) || names.Contains("sd/", StringComparison.OrdinalIgnoreCase));

    private static bool IsCard(string root)
    {
        if (Hotplug(root) is not var (media, _) || !media) return false;
        var (usb, model) = About(root); var (beside, usbName) = OnDevice(root);
        return IsCardReader(media, usb, beside, $"{model}\n{usbName}");
    }

    private static (bool Usb, string Model) About(string root)
    {
        using var h = Open(Volume(root), 0); var o = new byte[1024];
        if (h.IsInvalid || !DeviceIoControl(h, 0x2D1400 /* storage property: the device */, new byte[12], 12, o, o.Length - 1, out int got, IntPtr.Zero)) return (true, "");   // unknown: as a USB device
        string Text(int at) { int off = BitConverter.ToInt32(o, at); return off > 0 && off < got ? Encoding.ASCII.GetString(o, off, Array.IndexOf<byte>(o, 0, off) - off).Trim() : ""; }
        return (BitConverter.ToInt32(o, 28) == 7 /*BusTypeUsb*/, $"{Text(12)} {Text(16)}".Trim());   // vendor, product
    }

    /// How many disks sit on the same device as this one (itself included), and what that device calls itself on the USB bus.
    private static (int Disks, string Name) OnDevice(string root)
    {
        var all = DisksWithParents();
        if (Number(Volume(root)) is not { } mine || all.FirstOrDefault(d => d.Number == mine) is not { Path: not null } me) return (0, "");
        var key = new DevPropKey { Id = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Pid = 4 };   // DEVPKEY_Device_BusReportedDeviceDesc
        var buf = new byte[512]; int size = buf.Length;
        string name = CM_Get_DevNode_PropertyW(me.Parent, ref key, out _, buf, ref size, 0) == 0 ? Encoding.Unicode.GetString(buf, 0, size).TrimEnd('\0') : "";
        return (all.Where(d => d.Parent == me.Parent).Select(d => d.Number).Distinct().Count(), name);
    }

    private static SafeFileHandle Open(string path, uint access) => CreateFileW(path, access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)] private struct DevPropKey { public Guid Id; public uint Pid; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll")] private static extern bool FlushFileBuffers(SafeFileHandle h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid cls, string? deviceId, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string? deviceId, [Out] char[] buffer, int len, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_PropertyW(string path, ref DevPropKey key, out uint type, [Out] byte[] buffer, ref int size, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_PropertyW(uint node, ref DevPropKey key, out uint type, [Out] byte[] buffer, ref int size, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint node, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_Registry_PropertyW(uint node, int property, out int type, out int value, ref int size, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Request_Device_EjectW(uint node, out int vetoType, StringBuilder vetoName, int len, int flags);
}
