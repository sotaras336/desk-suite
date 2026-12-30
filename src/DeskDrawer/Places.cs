using System.IO;
using System.Runtime.InteropServices;

namespace DeskDrawer;

/// The places that are not folders on disk: the Recycle Bin ("bin:" and "bin:<its file on disk>") and the Network ("net:" lists the computers, "net:\\NAME" the shares of one).
/// Both are read through the shell's own item list, the way Mtp reads a phone, on a thread of their own so a slow network never holds the window.
/// A share itself is an ordinary path (\\NAME\share), so once you step into one the normal folder code takes over.
internal static class Places
{
    internal const string BinTag = "bin:", NetTag = "net:", LibrariesTag = "shell:Libraries";
    internal static bool IsBin(string? p) => p != null && p.StartsWith(BinTag, StringComparison.Ordinal);
    internal static bool IsNet(string? p) => p != null && p.StartsWith(NetTag, StringComparison.Ordinal);
    internal static bool Is(string? p) => IsBin(p) || IsNet(p);
    /// One thing inside the Recycle Bin (the bin itself is exactly "bin:").
    internal static bool IsBinItem(string? p) => IsBin(p) && p!.Length > BinTag.Length;

    internal static string Title(string p) => IsBin(p) ? "Recycle Bin" : p == NetTag ? "Network" : p[NetTag.Length..].TrimStart('\\');
    internal static string Glyph(string p) => IsBin(p) ? "\uE74D" : "\uE839";
    internal static string? EmptyText(string? p) => IsBin(p) ? "The Recycle Bin is empty" : p == NetTag ? "No computers found on the network.\nWindows only lists them when network discovery is on. Type \\\\name in the address bar to go to one." : null;

    /// Where "up" goes: the Bin and the Network sit beside This PC; a computer's shares are inside Network; a share's top folder goes back up to its computer.
    internal static string? Parent(string? p)
    {
        if (p == null) return null;
        if (IsBin(p)) return null;
        if (p == NetTag) return "shell:ThisPC";
        if (IsNet(p)) return NetTag;
        if (p.StartsWith(@"\\", StringComparison.Ordinal) && !p.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var seg = p.TrimEnd('\\')[2..].Split('\\');
            if (seg.Length == 2) return NetTag + @"\\" + seg[0];   // \\SERVER\share is the top of a share
        }
        return null;
    }

    // ---------- libraries ----------

    /// Documents, Music, Pictures, Videos: the folders behind Windows' four standard libraries (where a new file is saved by default).
    internal static List<(string Name, string Path)> Libraries()
    {
        var l = new List<(string, string)>();
        foreach (var (name, f) in new[] { ("Documents", Environment.SpecialFolder.MyDocuments), ("Music", Environment.SpecialFolder.MyMusic), ("Pictures", Environment.SpecialFolder.MyPictures), ("Videos", Environment.SpecialFolder.MyVideos) })
            if (Environment.GetFolderPath(f) is { Length: > 0 } p && Reach.Dir(p)) l.Add((name, p));
        return l;
    }

    // ---------- network ----------

    private static IShellItem? Item(string parsing)
    {
        var iid = typeof(IShellItem).GUID;
        return Mtp.SHCreateItemFromParsingName(parsing, IntPtr.Zero, ref iid, out var it) >= 0 ? it : null;
    }

    /// The computers (path "net:") or, for "net:\\NAME", the shares of that computer. Each row: name, the path that opens it. Throws a sentence the window can show.
    private static (List<(string Name, string Path, bool IsDir)> List, long At)? _pcs;
    internal static void ForgetNetwork() => _pcs = null;

    internal static List<(string Name, string Path, bool IsDir)> Network(string path) => Mtp.Sta(() =>
    {
        var list = new List<(string, string, bool)>();
        bool top = path == NetTag;
        if (top && _pcs is { } kept && Environment.TickCount64 - kept.At < 120_000) return kept.List;   // Windows itself takes about 30 s to look at the network: the answer is kept for two minutes (Refresh looks again)
        var root = Item(top ? "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}" : path[NetTag.Length..]) ?? throw new IOException(top ? "Windows can't list the network right now." : "Can't reach " + Title(path) + ". It may be off. Press F5 to try again.");
        foreach (var c in Mtp.Children(root))
        {
            string parse = Mtp.NameOf(c, Mtp.DesktopAbsoluteParsing), name = Mtp.NameOf(c, Mtp.Normal);
            if (!parse.StartsWith(@"\\", StringComparison.Ordinal) || name.Length == 0) continue;   // not a computer or a share (a media device, a printer)
            c.GetAttributes(Mtp.Folder, out uint a); if (!top && (a & Mtp.Folder) == 0) continue;
            list.Add((name, top ? NetTag + parse : parse, true));
        }
        if (top) _pcs = (list, Environment.TickCount64);
        return list;
    });

    // ---------- recycle bin ----------

    internal sealed record BinRow(string Name, string Key, string From, DateTime Deleted, long Size, bool IsDir);
    private static readonly PropKey DateDeleted = new() { Fmt = new("9B174B33-40FF-11D2-A27E-00C04FC30871"), Pid = 3 };

    private static IShellItem? Bin() => Item("::{645FF040-5081-101B-9F08-00AA002F954E}");

    /// The key of an item is its place inside the bin's own folder on disk (C:\$Recycle.Bin\S-1-5...\$R1A2B3C.txt): unique, and the same on every read.
    private static string KeyOf(IShellItem i) => BinTag + Mtp.NameOf(i, Mtp.DesktopAbsoluteParsing);

    internal static List<BinRow> BinItems() => Mtp.Sta(() =>
    {
        var list = new List<BinRow>();
        if (Bin() is not { } bin) throw new IOException("Windows can't open the Recycle Bin right now.");
        foreach (var c in Mtp.Children(bin))
        {
            string shown = Mtp.NameOf(c, Mtp.Normal), key = KeyOf(c); if (shown.Length == 0 || key.Length == BinTag.Length) continue;
            int cut = shown.LastIndexOf('\\');   // Windows names a bin item by the whole path it was deleted from
            string name = shown[(cut + 1)..], from = cut > 0 ? shown[..cut] : "";
            // That display name drops the extension when Windows hides extensions (the default) and always for .url and .lnk; the bin's own record has the real name
            if (Path.GetFileName(FileJob.CameFrom(key[BinTag.Length..])) is { Length: > 0 } real) name = real;
            c.GetAttributes(Mtp.Folder | Mtp.Stream, out uint a);
            DateTime when = DateTime.MinValue; long size = 0;
            if (Mtp.Props(c) is { } ps)
            {
                var d = DateDeleted; int hr = ps.GetValue(ref d, out var dv);
                if (hr >= 0 && dv.Vt == 64) when = DateTime.FromFileTimeUtc(dv.Value).ToLocalTime();
                else if (hr >= 0 && dv.Vt == 7) when = DateTime.SpecifyKind(DateTime.FromOADate(BitConverter.Int64BitsToDouble(dv.Value)), DateTimeKind.Utc).ToLocalTime();   // the bin hands its date over as an OLE date, in UTC
                if (Mtp.Number(ps, ref Mtp.Size, out long sz)) size = sz;
            }
            list.Add(new BinRow(name, key, from, when, size, (a & Mtp.Folder) != 0 && (a & Mtp.Stream) == 0));
        }
        return list;
    });

    /// The shell item of one thing in the bin, found by its key; null when it is gone (emptied, restored, deleted for good). Runs on an STA thread (ShellOps does).
    internal static IShellItem? BinItem(string key)
    {
        if (Bin() is not { } bin) return null;
        foreach (var c in Mtp.Children(bin)) if (string.Equals(KeyOf(c), key, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }

    /// The wanted things in the bin (all of them when not said), from one reading of it.
    internal static Dictionary<string, IShellItem> BinMap(HashSet<string>? wanted = null)
    {
        var map = new Dictionary<string, IShellItem>(StringComparer.OrdinalIgnoreCase);
        if (Bin() is { } bin) foreach (var c in Mtp.Children(bin)) { var k = KeyOf(c); if (wanted == null || wanted.Contains(k)) map[k] = c; }
        return map;
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray { [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv); }   // only the first method is used
    [DllImport("shell32.dll")] private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr pidl);
    [DllImport("shell32.dll")] private static extern int SHCreateShellItemArrayFromIDLists(uint count, IntPtr[] pidls, out IShellItemArray array);

    /// Puts these back where they were deleted from; a name that is taken by now is asked about first. Returns how many left the bin.
    internal static int Restore(IEnumerable<string> keys)
    {
        ShellOps.LastError = null;   // none of it left the bin and no error = you said no
        return FileJob.Restore(keys.ToList(), IntPtr.Zero, Undelete);
    }

    /// The bin's own "undelete", once for all of them. Returns how many really left the bin: a verb that was started is not an item restored.
    private static int Undelete(IEnumerable<string> keys)
    {
        var want = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Mtp.Sta(() =>
        {
            var found = BinMap(want); if (found.Count == 0) return 0;
            var pidls = new List<IntPtr>();
            try
            {
                foreach (var item in found.Values) if (SHGetIDListFromObject(item, out var pidl) >= 0) pidls.Add(pidl);
                var iid = new Guid("000214E4-0000-0000-C000-000000000046"); var bhid = new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5");   // IContextMenu, BHID_SFUIObject
                if (pidls.Count > 0 && SHCreateShellItemArrayFromIDLists((uint)pidls.Count, pidls.ToArray(), out var array) >= 0 && array.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var menu) >= 0 && menu != IntPtr.Zero)
                    InvokeVerb(menu, "undelete");
            }
            finally { foreach (var p in pidls) Marshal.FreeCoTaskMem(p); }
            return found.Count - BinMap(want).Count;
        });
    }

    // IContextMenu: QueryContextMenu then InvokeCommand with a verb, called through the vtable (slots 3 and 4 after IUnknown's three) to avoid a second interface declaration.
    [StructLayout(LayoutKind.Sequential)]
    private struct CmInvoke { public int Size; public uint Mask; public IntPtr Hwnd; public IntPtr Verb, Params, Dir; public int Show; public uint HotKey; public IntPtr Icon; }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryFn(IntPtr self, IntPtr menu, uint index, uint first, uint last, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InvokeFn(IntPtr self, ref CmInvoke info);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr h);

    private static bool InvokeVerb(IntPtr cm, string verb)
    {
        IntPtr menu = CreatePopupMenu(), v = Marshal.StringToHGlobalAnsi(verb);
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(cm);
            var query = Marshal.GetDelegateForFunctionPointer<QueryFn>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
            var invoke = Marshal.GetDelegateForFunctionPointer<InvokeFn>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
            query(cm, menu, 0, 1, 0x7FFF, 0);   // the verbs must exist before one can be called by name
            var info = new CmInvoke { Verb = v, Show = 1, Mask = 0x100 /* CMIC_MASK_NOASYNC: finished when this returns; the thread ends right after */ }; info.Size = Marshal.SizeOf(info);
            return invoke(cm, ref info) >= 0;
        }
        finally { Marshal.FreeHGlobal(v); DestroyMenu(menu); Marshal.Release(cm); }
    }

    /// Empties the bin for good, after asking in DeskDrawer's own window.
    internal static bool Empty(IntPtr owner)
    {
        bool ok = FileJob.EmptyBin(owner, out var error);
        ShellOps.LastError = error;
        return ok;
    }
}
