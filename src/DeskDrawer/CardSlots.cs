using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskDrawer;

/// Card-reader slots and USB sticks: is something in them? An empty slot can take 25 s to answer (the test PC's dock, 27 Dec) and used to be listed
/// anyway. The question is never asked on a window's thread nor on the thread pool, and never twice at once for one slot.
internal static class CardSlots
{
    private sealed class Slot { public bool? Present; public bool Asking, Again, Out; }
    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.OrdinalIgnoreCase);
    /// A card or stick turned out to be there, or gone. Raised on the asking thread.
    internal static event Action? Changed;
    internal static Func<string, int> Ask = VolumeError;          // the self-test stands in a slow or empty slot
    internal static Func<string, bool> IsRemovable = root => GetDriveType(root) == 2 /*DRIVE_REMOVABLE*/;   // reads what Windows already knows: never touches the disk

    /// Nothing in it: not ready (21), no media (1112), or what the test PC's empty slot gives (1117, 34). Any other error is a card that is there but
    /// can't be read (1005 unformatted, 1392 damaged): that one stays listed, so it can be ejected.
    internal static bool Empty(int error) => error is 21 or 34 or 1112 or 1117;

    /// To be shown in a list of drives? Never waits: a slot not heard from yet is left out, and Changed is raised if it turns out to hold something.
    internal static bool Listed(string root)
    {
        if (!IsRemovable(root)) return true;
        lock (Slots) if (Slots.TryGetValue(root, out var s)) return s.Present == true;
        Check(root); return false;
    }

    internal static bool KnownEmpty(string root) { lock (Slots) return Slots.TryGetValue(root, out var s) && s.Present == false; }

    /// Windows says a disk or card arrived or left: ask every slot again.
    internal static void CheckAll() { foreach (var d in DriveInfo.GetDrives()) if (IsRemovable(d.Name)) Check(d.Name); }

    /// We released this card: not listed, nor looked into (that could mount it again), until something arrives in the slot.
    internal static void Ejected(string root) { lock (Slots) { if (!Slots.TryGetValue(root, out var s)) Slots[root] = s = new Slot(); s.Present = false; s.Out = true; } Changed?.Invoke(); }

    /// Windows says these letters left, or something arrived in them (bit 0 = A:). What left is off the list at once, not when a slow slot says so.
    internal static void Moved(uint mask, bool arrived)
    {
        bool changed = false;
        lock (Slots) foreach (var (root, s) in Slots)
            if ((mask & (1u << (char.ToUpperInvariant(root[0]) - 'A'))) != 0) { if (arrived) s.Out = false; else { changed |= s.Present == true; s.Present = false; } }
        if (changed) Changed?.Invoke();
    }

    internal static void Check(string root)
    {
        Slot s;
        lock (Slots)
        {
            if (!Slots.TryGetValue(root, out s!)) Slots[root] = s = new Slot();
            if (s.Out) return;
            if (s.Asking) { s.Again = true; return; }
            s.Asking = true;
        }
        new Thread(() =>
        {
            while (true)
            {
                lock (Slots) if (s.Out) { s.Asking = s.Again = false; return; }   // released meanwhile: a question queued earlier must not look into it
                bool present; try { present = !Empty(Ask(root)); } catch { present = true; }
                bool changed, again;
                lock (Slots) { present &= !s.Out; changed = (s.Present == true) != present; s.Present = present; again = s.Again; s.Again = false; if (!again) s.Asking = false; }
                if (changed) Changed?.Invoke();
                if (!again) return;
            }
        }) { IsBackground = true, Name = "DeskDrawer card slot" }.Start();
    }

    /// Windows answers a card's name and size from memory, and some readers never say the card has left (30 Dec: E: still there with nothing in it).
    /// Only a real read tells. The same rule as DeskBar's eject.cpp.
    private static int VolumeError(string root)
    {
        int error = NameError(root);
        if (Empty(error)) return error;
        long size = 0; try { size = new DriveInfo(root).TotalSize; } catch { }
        int read = ReadError($@"\\.\{root[0]}:", size);
        return Empty(read) ? read : error;
    }

    /// One block somewhere new, past every cache. 0 = it answered, or we can't tell (not allowed, or no answer in 30 s).
    internal static int ReadError(string path, long size)
    {
        IntPtr h = CreateFileW(path, 0x80000000 /*read*/, 3 /*share read, write*/, IntPtr.Zero, 3 /*open*/, 0x20000000 | 0x40000000 /*no buffering, overlapped*/, IntPtr.Zero);
        if (h == -1) return 0;
        IntPtr buffer = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 4), over = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>()), done = CreateEventW(IntPtr.Zero, true, false, null);
        try
        {
            long at = size >= 8192 ? Random.Shared.NextInt64(size / 4096) * 4096 : 0;
            Marshal.StructureToPtr(new NativeOverlapped { OffsetLow = (int)at, OffsetHigh = (int)(at >> 32), EventHandle = done }, over, false);
            if (ReadFile(h, buffer, 4096, IntPtr.Zero, over)) return 0;
            int error = Marshal.GetLastWin32Error();
            if (error != 997 /*on its way*/) return error;
            if (WaitForSingleObject(done, 30000) != 0) CancelIoEx(h, over);
            return GetOverlappedResult(h, over, out _, true) ? 0 : Marshal.GetLastWin32Error();
        }
        finally { CloseHandle(h); CloseHandle(done); Marshal.FreeHGlobal(over); VirtualFree(buffer, 0, 0x8000); }
    }

    private static int NameError(string root)
    {
        SetThreadErrorMode(1 /*SEM_FAILCRITICALERRORS*/, out _);   // no "there is no disk in the drive" box
        var name = new StringBuilder(261); var fs = new StringBuilder(261);
        for (int tries = 0; ; tries++)
        {
            if (GetVolumeInformationW(root, name, 261, out _, out _, out _, fs, 261)) return 0;
            int e = Marshal.GetLastWin32Error();
            if (e != 1110 /*the media may have changed: ask once more*/ || tries > 0) return e;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateEventW(IntPtr security, bool manual, bool set, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(IntPtr file, IntPtr buffer, int size, IntPtr read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(IntPtr file, IntPtr overlapped, out int read, bool wait);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(IntPtr file, IntPtr overlapped);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr address, nint size, uint type, uint protect);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr address, nint size, uint type);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeInformationW(string root, StringBuilder name, int nameSize, out uint serial, out uint maxPart, out uint flags, StringBuilder fs, int fsSize);
    [DllImport("kernel32.dll")] private static extern bool SetThreadErrorMode(uint mode, out uint old);
}
