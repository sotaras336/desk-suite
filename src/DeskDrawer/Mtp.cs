using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DeskDrawer;

/// The shell's own item interfaces (what File Explorer is built on). Declared in full, in vtable order, because the phone's folders have no path on disk.
[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetParent(out IShellItem parent);
    [PreserveSig] int GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    [PreserveSig] int GetAttributes(uint mask, out uint attrs);
    [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
}

[StructLayout(LayoutKind.Sequential)] internal struct PropKey { public Guid Fmt; public uint Pid; }

[StructLayout(LayoutKind.Explicit, Size = 24)] internal struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public long Value; }   // only the number kinds are read

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropKey key);
    [PreserveSig] int GetValue(ref PropKey key, out PropVariant value);
    [PreserveSig] int SetValue(ref PropKey key, ref PropVariant value);
    [PreserveSig] int Commit();
}

[ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumShellItems
{
    [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
    [PreserveSig] int Skip(uint count);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumShellItems clone);
}

/// A phone (or camera, tablet) plugged in as a "portable device". Windows shows it under This PC but gives it no drive letter and no path, so none of the
/// folder code can reach it. Here it is a made-up path, "mtp:Phone name\Internal storage\DCIM", and each step is found by name through the shell's own item list.
/// Everything that touches the phone runs on a thread of its own: the phone answers slowly, and the window must not wait for it.
internal static class Mtp
{
    internal const string Tag = "mtp:";
    internal static bool Is(string? p) => p != null && p.StartsWith(Tag, StringComparison.Ordinal);
    internal sealed record Item(string Name, bool IsDir, long Size, DateTime Modified);

    internal const uint Normal = 0x00000000, ParentRelativeEditing = 0x80031001, DesktopAbsoluteParsing = 0x80028000, Folder = 0x20000000, Stream = 0x00400000;
    private static readonly Guid BhidEnumItems = new("94F60519-2850-4924-AA5A-D15E84868039");
    private static readonly Guid ShellFolderLikePcFolder = new("20D04FE0-3AEA-1069-A2D8-08002B30309D");
    internal static PropKey Size = new() { Fmt = new("B725F130-47EF-101A-A5F1-02608C9EEBAC"), Pid = 12 }, Modified = new() { Fmt = new("B725F130-47EF-101A-A5F1-02608C9EEBAC"), Pid = 14 };
    private static PropKey Free = new() { Fmt = new("9B174B35-40FF-11D2-A27E-00C04FC30871"), Pid = 2 }, Capacity = new() { Fmt = new("9B174B35-40FF-11D2-A27E-00C04FC30871"), Pid = 3 };
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] internal static extern int SHCreateItemFromParsingName(string path, IntPtr bc, ref Guid iid, out IShellItem item);

    /// Runs on a fresh single-threaded-apartment thread (the shell wants one) and waits for it.
    internal static T Sta<T>(Func<T> f)
    {
        T r = default!; Exception? err = null;
        ShellOps.RunSta(() => { try { r = f(); } catch (Exception e) { err = e; } });
        if (err != null) throw err;
        return r;
    }

    internal static IEnumerable<IShellItem> Children(IShellItem folder)
    {
        var bhid = BhidEnumItems; var riid = typeof(IEnumShellItems).GUID;
        if (folder.BindToHandler(IntPtr.Zero, ref bhid, ref riid, out var ppv) < 0 || ppv == IntPtr.Zero) yield break;
        var en = (IEnumShellItems)Marshal.GetObjectForIUnknown(ppv); Marshal.Release(ppv);
        while (en.Next(1, out var item, out uint got) == 0 && got == 1) yield return item;
    }

    internal static IPropertyStore? Props(IShellItem i)
    {
        var iid = typeof(IPropertyStore).GUID; var bhid = new Guid("0384E1A4-1523-439C-A4C8-AB911052F586");   // BHID_PropertyStore
        if (i.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var ppv) < 0 || ppv == IntPtr.Zero) return null;
        var ps = (IPropertyStore)Marshal.GetObjectForIUnknown(ppv); Marshal.Release(ppv); return ps;
    }

    /// A number the phone knows about an item (a size, a date as a Windows file time); false when it does not say.
    internal static bool Number(IPropertyStore ps, ref PropKey key, out long v)
    {
        v = 0; if (ps.GetValue(ref key, out var pv) < 0) return false;
        if (pv.Vt is 20 or 21 or 64) { v = pv.Value; return true; }   // VT_I8, VT_UI8, VT_FILETIME
        if (pv.Vt is 18 or 19) { v = (uint)pv.Value; return true; }
        return false;
    }

    internal static string NameOf(IShellItem i, uint kind) => i.GetDisplayName(kind, out var n) >= 0 ? n : "";

    private static IShellItem? ThisPc()
    {
        var iid = typeof(IShellItem).GUID;
        return SHCreateItemFromParsingName("::{" + ShellFolderLikePcFolder.ToString().ToUpperInvariant() + "}", IntPtr.Zero, ref iid, out var pc) >= 0 ? pc : null;
    }

    /// The portable devices under This PC: their shell items are the ones with a "\\?\usb#..." parsing name instead of a drive letter.
    private static IEnumerable<(string Name, IShellItem Item)> DeviceItems()
    {
        if (ThisPc() is not { } pc) yield break;
        foreach (var c in Children(pc))
        {
            string parse = NameOf(c, DesktopAbsoluteParsing);
            if (parse.Contains(@"\\?\", StringComparison.Ordinal) && NameOf(c, Normal) is { Length: > 0 } name) yield return (name, c);
        }
    }

    internal static List<string> Devices() => Sta(() => DeviceItems().Select(d => d.Name).ToList());

    /// The name of the device behind a plug-in notification once its storage can be read (unlocked and allowed), else null.
    internal static string? ReadyDevice(string interfacePath) => Sta(() =>
    {
        string id = interfacePath[..interfacePath.LastIndexOf('#')];   // without the interface kind at the end
        foreach (var (name, item) in DeviceItems())
            if (NameOf(item, DesktopAbsoluteParsing).Contains(id, StringComparison.OrdinalIgnoreCase)) return Children(item).Any() ? name : null;
        return null;
    });

    /// The shell item for a made-up path, found by walking down the names; null when something on the way is gone (a phone unplugged, a folder deleted).
    /// Must run on an STA thread (ShellOps does).
    internal static IShellItem? Resolve(string path)
    {
        var seg = path[Tag.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries); if (seg.Length == 0) return null;
        IShellItem? cur = null;
        foreach (var d in DeviceItems()) if (string.Equals(d.Name, seg[0], StringComparison.OrdinalIgnoreCase)) { cur = d.Item; break; }
        for (int i = 1; cur != null && i < seg.Length; i++)
        {
            IShellItem? next = null; int same = 0;
            foreach (var c in Children(cur)) if (string.Equals(NameOf(c, ParentRelativeEditing), seg[i], StringComparison.OrdinalIgnoreCase)) { next ??= c; same++; }
            cur = same == 1 ? next : null;   // two siblings that differ only by case (a phone's file system allows it): refuse rather than touch the wrong one
        }
        return cur;
    }

    /// Open for one whole job: the Recycle Bin and each phone folder are listed once, not once per item (a fresh walk for every item made big jobs crawl).
    internal sealed class Opener
    {
        private Dictionary<string, IShellItem>? _bin;
        private readonly Dictionary<string, Dictionary<string, IShellItem?>> _dirs = new(StringComparer.Ordinal);

        public IShellItem? Open(string path, out int hr)
        {
            IShellItem? item = null;
            if (Places.IsBinItem(path)) (_bin ??= Places.BinMap()).TryGetValue(path, out item);
            else if (Is(path) && Parent(path) is { } dir)
            {
                if (!_dirs.TryGetValue(dir, out var names))
                {
                    _dirs[dir] = names = new(StringComparer.OrdinalIgnoreCase);
                    if (Resolve(dir) is { } folder) foreach (var c in Children(folder)) { var n = NameOf(c, ParentRelativeEditing); names[n] = names.ContainsKey(n) ? null : c; }   // two that differ only by case: neither
                }
                names.TryGetValue(Leaf(path), out item);
            }
            else return Mtp.Open(path, out hr);
            hr = item == null ? unchecked((int)0x80070002) : 0; return item;
        }
    }

    /// What is in a phone folder. Throws a sentence the window can show.
    internal static List<Item> Read(string path) => Sta(() =>
    {
        var dir = Resolve(path) ?? throw new IOException("Can't reach the phone. Is it still plugged in and unlocked, in File transfer mode?");
        var list = new List<Item>();
        foreach (var c in Children(dir))
        {
            string name = NameOf(c, ParentRelativeEditing); if (name.Length == 0 || name.Any(ch => ch < ' ' || ch == '\\')) continue;   // a name with a line break or backslash would split a path list or a path: not shown
            c.GetAttributes(Folder | Stream, out uint a);
            bool isDir = (a & Folder) != 0 && (a & Stream) == 0;   // a .zip on a phone is a "folder" to the shell, but it is a file
            long size = 0; DateTime when = DateTime.MinValue;
            var ps = Props(c);
            if (ps != null)
            {
                if (!isDir && Number(ps, ref Size, out long sz)) size = sz;
                if (Number(ps, ref Modified, out long ft) && ft > 0) when = DateTime.FromFileTimeUtc(ft).ToLocalTime();
            }
            list.Add(new Item(name, isDir, size, when));
        }
        return list;
    });

    /// Free and total bytes of the device's storages together (internal, plus a card); (0, 0) when the phone does not say: locked, or not in File transfer.
    internal static (long Free, long Total) Space(string device) => Sta(() =>
    {
        long free = 0, total = 0;
        try
        {
            if (Resolve(Tag + device) is { } root)
                foreach (var s in Children(root))
                    if (Props(s) is { } p && Number(p, ref Capacity, out long cap) && cap > 0 && Number(p, ref Free, out long fr)) { free += fr; total += cap; }
        }
        catch { }
        return (free, total);
    });

    /// The parent of a phone path, or null at the device itself (whose parent is This PC).
    internal static string? Parent(string path) { int i = path.LastIndexOf('\\'); return i < 0 ? null : path[..i]; }
    internal static string Leaf(string path) { int i = path.LastIndexOf('\\'); return i < 0 ? path[Tag.Length..] : path[(i + 1)..]; }

    /// The files of a drag or a copy that include phone items travel as plain text in a format of their own (a real file-drop list would send File Explorer after paths that do not exist).
    internal const string Format = "DeskDrawer.PhonePaths";
    internal static IShellItem? Open(string path, out int hr)
    {
        IShellItem? item;
        if (Is(path)) { item = Resolve(path); hr = item == null ? unchecked((int)0x80070002) : 0; return item; }
        if (Places.IsBinItem(path)) { item = Places.BinItem(path); hr = item == null ? unchecked((int)0x80070002) : 0; return item; }   // a Recycle Bin item: found in the bin itself, not as the hidden file it is on disk
        var iid = typeof(IShellItem).GUID; hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item); return hr >= 0 ? item : null;
    }
}
