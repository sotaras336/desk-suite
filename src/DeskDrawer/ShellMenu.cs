using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskDrawer;

/// The real Windows right-click menu for files and folders (every "Open with", "Send to", 7-Zip, Git... extension), through IContextMenu.
/// Used for "More options" in DeskDrawer's own menu.
public static class ShellMenu
{
    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string name, out uint eaten, out IntPtr pidl, ref uint attrs);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr enumIdList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint attrs);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr reserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, IntPtr strret);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr newPidl);
    }

    [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize; public uint fMask; public IntPtr hwnd; public IntPtr lpVerb; public IntPtr lpParameters; public IntPtr lpDirectory;
        public int nShow; public uint dwHotKey; public IntPtr hIcon; public IntPtr lpTitle; public IntPtr lpVerbW; public IntPtr lpParametersW; public IntPtr lpDirectoryW; public IntPtr lpTitleW; public POINT ptInvoke;
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint flags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX info);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint type, IntPtr reserved, IntPtr name, uint cch);
    }
    // .NET leaves a base interface's methods out of a derived COM interface's table, so these two list them all again. With "IContextMenu2 : IContextMenu" the
    // submenu message went to QueryContextMenu instead, which renumbered the menu: picked entries then did nothing, or ran something else.
    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu2
    {
        void _QueryContextMenu(); void _InvokeCommand(); void _GetCommandString();
        [PreserveSig] int HandleMenuMsg(uint msg, IntPtr wp, IntPtr lp);
    }
    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu3
    {
        void _QueryContextMenu(); void _InvokeCommand(); void _GetCommandString(); void _HandleMenuMsg();
        [PreserveSig] int HandleMenuMsg2(uint msg, IntPtr wp, IntPtr lp, out IntPtr result);
    }

    [DllImport("shell32.dll")] private static extern int SHGetDesktopFolder(out IShellFolder desktop);
    [StructLayout(LayoutKind.Sequential)]
    private struct DEFCONTEXTMENU { public IntPtr hwnd, pcmcb, pidlFolder, psf; public uint cidl; public IntPtr apidl, punkAssociationInfo; public uint cKeys; public IntPtr aKeys; }
    [DllImport("shell32.dll")] private static extern int SHCreateDefaultContextMenu(ref DEFCONTEXTMENU menu, ref Guid riid, out IntPtr ppv);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int AssocQueryKeyW(int flags, int key, string assoc, string? extra, out IntPtr hkey);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHParseDisplayName(string name, IntPtr bc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
    [DllImport("shell32.dll")] private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr pidlLast);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr p);
    [DllImport("shell32.dll")] private static extern int SHDoDragDrop(IntPtr hwnd, IntPtr dataObject, IntPtr dropSource, uint okEffects, out uint effect);
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");

    /// Drags files the way File Explorer does: the shell's own data object for them (every format other apps look for, not just a file list) and Windows' own
    /// drag loop and drag image. False when the shell can't make one (items from several folders, as in search results): the caller falls back to WPF's drag.
    public static bool Drag(IReadOnlyList<string> paths, IntPtr owner, uint okEffects, out uint effect)
    {
        effect = 0; var pidls = new List<IntPtr>(); var children = new List<IntPtr>(); IShellFolder? folder = null; string? parent = null;
        try
        {
            foreach (var p in paths)
            {
                string dir = System.IO.Path.GetDirectoryName(p.TrimEnd('\\')) ?? p; parent ??= dir;
                if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;   // one data object = one folder
                if (SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _) != 0) return false; pidls.Add(pidl);
                var iid = IID_IShellFolder; if (SHBindToParent(pidl, ref iid, out var ppv, out var last) != 0) return false;
                folder ??= (IShellFolder)Marshal.GetObjectForIUnknown(ppv); Marshal.Release(ppv); children.Add(last);
            }
            if (folder == null || children.Count == 0) return false;
            var iidData = IID_IDataObject;
            if (folder.GetUIObjectOf(owner, (uint)children.Count, children.ToArray(), ref iidData, IntPtr.Zero, out var data) != 0 || data == IntPtr.Zero) return false;
            try { return SHDoDragDrop(owner, data, IntPtr.Zero, okEffects, out effect) >= 0; } finally { Marshal.Release(data); }
        }
        catch { return false; }
        finally { foreach (var p in pidls) CoTaskMemFree(p); }
    }
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr h);

    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046"), IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");
    private const uint CMF_NORMAL = 0, CMF_EXTENDEDVERBS = 0x100, CMF_SYNCCASCADEMENU = 0x1000, CMIC_MASK_UNICODE = 0x4000, CMIC_MASK_PTINVOKE = 0x20000000;

    internal sealed class Bound : IDisposable
    {
        public IContextMenu Menu = null!; public IContextMenu2? Menu2; public IContextMenu3? Menu3;
        public string Folder = "";   // the first file's folder: where commands run
        private readonly List<IntPtr> _pidls = new();
        private readonly List<Microsoft.Win32.RegistryKey> _keys = new();
        public static Bound? Create(IReadOnlyList<string> paths, IntPtr owner)
        {
            if (paths.Count == 0) return null;
            var b = new Bound(); var children = new List<IntPtr>(); IShellFolder? folder = null;
            b.Folder = System.IO.Path.GetDirectoryName(paths[0].TrimEnd('\\')) ?? paths[0];
            bool oneFolder = paths.All(p => string.Equals(System.IO.Path.GetDirectoryName(p.TrimEnd('\\')) ?? p, b.Folder, StringComparison.OrdinalIgnoreCase));
            try
            {
                foreach (var p in paths)
                {
                    if (SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _) != 0) continue; b._pidls.Add(pidl);
                    if (!oneFolder) continue;
                    var iid = IID_IShellFolder;
                    if (SHBindToParent(pidl, ref iid, out var ppv, out var last) != 0) continue;
                    folder ??= (IShellFolder)Marshal.GetObjectForIUnknown(ppv); Marshal.Release(ppv); children.Add(last);
                }
                var cmIid = IID_IContextMenu; IntPtr cm;
                if (!oneFolder) cm = b.AcrossFolders(paths, owner, cmIid);
                else if (folder == null || children.Count == 0 || folder.GetUIObjectOf(owner, (uint)children.Count, children.ToArray(), ref cmIid, IntPtr.Zero, out cm) != 0) cm = IntPtr.Zero;
                if (cm == IntPtr.Zero) { b.Dispose(); return null; }
                var obj = Marshal.GetObjectForIUnknown(cm); Marshal.Release(cm);
                b.Menu = (IContextMenu)obj; b.Menu2 = obj as IContextMenu2; b.Menu3 = obj as IContextMenu3;
                return b;
            }
            catch { b.Dispose(); return null; }
        }
        /// Files from several folders (search results): no one folder holds them, so the menu is made from their whole paths and the registry keys of what they are.
        private IntPtr AcrossFolders(IReadOnlyList<string> paths, IntPtr owner, Guid cmIid)
        {
            if (_pidls.Count == 0 || SHGetDesktopFolder(out var desktop) != 0) return IntPtr.Zero;
            _keys.AddRange(ClassKeys(paths));
            var handles = _keys.Select(k => k.Handle.DangerousGetHandle()).ToArray();
            var keys = GCHandle.Alloc(handles, GCHandleType.Pinned); var items = GCHandle.Alloc(_pidls.ToArray(), GCHandleType.Pinned);
            var psf = Marshal.GetComInterfaceForObject(desktop, typeof(IShellFolder));
            try
            {
                var d = new DEFCONTEXTMENU { hwnd = owner, psf = psf, cidl = (uint)_pidls.Count, apidl = items.AddrOfPinnedObject(), cKeys = (uint)handles.Length, aKeys = keys.AddrOfPinnedObject() };
                return SHCreateDefaultContextMenu(ref d, ref cmIid, out var cm) == 0 ? cm : IntPtr.Zero;
            }
            finally { Marshal.Release(psf); items.Free(); keys.Free(); }
        }
        public void Dispose() { foreach (var p in _pidls) CoTaskMemFree(p); _pidls.Clear(); foreach (var k in _keys) k.Dispose(); _keys.Clear(); }
    }

    /// The registry keys whose commands apply to all of these, most specific first: folders, one kind of file, or any files.
    internal static List<Microsoft.Win32.RegistryKey> ClassKeys(IReadOnlyList<string> paths)
    {
        var keys = new List<Microsoft.Win32.RegistryKey>();
        void Add(string name) { if (Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(name) is { } k) keys.Add(k); }
        int dirs = paths.Count(System.IO.Directory.Exists);
        if (dirs == paths.Count) { Add("Directory"); Add("Folder"); }
        else if (dirs == 0)
        {
            var kinds = paths.Select(p => System.IO.Path.GetExtension(p).ToLowerInvariant()).Distinct().ToList();
            if (kinds.Count == 1 && kinds[0].Length > 1)
            {
                // the program that opens this kind (Open, Edit, Print), following the user's own choice
                if (AssocQueryKeyW(0, 1 /*ASSOCKEY_CLASS*/, kinds[0], null, out var h) == 0)
                    keys.Add(Microsoft.Win32.RegistryKey.FromHandle(new Microsoft.Win32.SafeHandles.SafeRegistryHandle(h, true)));
                Add(@"SystemFileAssociations\" + kinds[0]);
                using var ext = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(kinds[0]);
                if (ext?.GetValue("PerceivedType") is string seen) Add(@"SystemFileAssociations\" + seen);
            }
            Add("*");
        }
        Add("AllFilesystemObjects");
        return keys;
    }

    // ---------- the shell's menu as data, so DeskDrawer can draw it in its own theme ----------

    public sealed class ShellEntry
    {
        public string Text = "", Gesture = ""; public uint Id; public bool Separator, Disabled, Checked, Default;
        public System.Windows.Media.ImageSource? Icon; public List<ShellEntry>? Children;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MENUITEMINFO
    {
        public uint cbSize, fMask, fType, fState, wID; public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData; public IntPtr dwTypeData; public uint cch; public IntPtr hbmpItem;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMenuItemInfoW(IntPtr hMenu, uint item, bool byPosition, ref MENUITEMINFO mii);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

    /// An open shell menu: its items as data, and the means to run one. Keep it alive while the menu is on screen, then Dispose.
    public sealed class Session : IDisposable
    {
        internal Bound B = null!; internal IntPtr Menu, Owner; public List<ShellEntry> Items = new(); internal System.Windows.Threading.Dispatcher? Home;   // Home: the shell thread that built it (COM objects must be used there)
        public void Invoke(uint id, int x, int y, Action<Exception>? failed = null)
        {
            void Go()
            {
                var info = new CMINVOKECOMMANDINFOEX { fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE, hwnd = Owner, lpVerb = (IntPtr)(id - 1), lpVerbW = (IntPtr)(id - 1), nShow = 1, ptInvoke = new POINT { X = x, Y = y } };
                info.cbSize = Marshal.SizeOf(info);
                info.lpDirectory = Marshal.StringToHGlobalAnsi(B.Folder); info.lpDirectoryW = Marshal.StringToHGlobalUni(B.Folder);
                try { B.Menu.InvokeCommand(ref info); }
                finally { Marshal.FreeHGlobal(info.lpDirectory); Marshal.FreeHGlobal(info.lpDirectoryW); }
            }
            if (Home == null) { Go(); return; }
            Home.BeginInvoke(() => { try { Go(); } catch (Exception ex) { failed?.Invoke(ex); } });   // a command that shows a dialog must not freeze DeskDrawer
        }
        public void Dispose()
        {
            void Free() { if (Menu != IntPtr.Zero) { DestroyMenu(Menu); Menu = IntPtr.Zero; } B?.Dispose(); }
            if (Home == null) Free(); else Home.BeginInvoke(Free);
        }
    }

    // Building the shell's menu loads every shell extension (OneDrive, Google Drive, 7-Zip, Git, Copilot...) and takes from half a second to several: it was done on DeskDrawer's UI thread,
    // so "Show more options" froze the window. It now runs on one long-lived STA thread; the first use also warms the extensions up.
    private static System.Windows.Threading.Dispatcher? _sta;
    private static readonly object _staLock = new();
    internal static System.Windows.Threading.Dispatcher Sta()
    {
        lock (_staLock)
        {
            if (_sta != null) return _sta;
            var ready = new ManualResetEventSlim();
            var t = new Thread(() => { _sta = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true, Name = "shell menu" };
            t.SetApartmentState(ApartmentState.STA); t.Start(); ready.Wait(); return _sta!;
        }
    }

    /// The menu thread never came back (a hung add-in): leave it where it is, so the next menu gets a thread of its own.
    internal static void Abandon() { lock (_staLock) _sta = null; }

    public static Task<Session?> OpenAsync(IntPtr owner, IReadOnlyList<string> paths, bool extended)
    {
        var d = Sta(); var tcs = new TaskCompletionSource<Session?>();
        d.BeginInvoke(() => { try { var s = Open(owner, paths, extended); if (s != null) s.Home = d; tcs.SetResult(s); } catch (Exception ex) { tcs.SetException(ex); } });
        return tcs.Task;
    }

    /// What Windows puts in this PC's menu for a file and for a folder (names and icons), so DeskDrawer can list them at once: building the real menu takes
    /// up to 7 s (OneDrive alone 2-3 s), so that now happens only after one of them is picked. Null until the warm-up has read it.
    public static List<ShellEntry>? FileSample, FolderSample;

    /// Reads the two samples in the background at start (which also loads the extensions, so the first pick is not the slow one).
    public static void WarmUp() => Sta().BeginInvoke(() =>
    {
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DeskDrawer menu sample"), file = System.IO.Path.Combine(dir, "sample.txt");
            System.IO.Directory.CreateDirectory(dir); if (!System.IO.File.Exists(file)) System.IO.File.WriteAllText(file, "");
            Open(IntPtr.Zero, new[] { file }, false)?.Dispose();   // the first build in a process comes up short: Store apps' entries (Quick Share, Notepad) and "Send to" are only there from the second
            using (var s = Open(IntPtr.Zero, new[] { file }, false)) FileSample = s?.Items;
            using (var s = Open(IntPtr.Zero, new[] { dir }, false)) FolderSample = s?.Items;
        }
        catch { }
    });

    // The text file's entries are not every file's: each kind (".exe", ".iso", ".jpg") has its own, read once from an empty file of that kind.
    // The value is null while the read is waiting its turn.
    private static readonly ConcurrentDictionary<string, List<ShellEntry>?> _kinds = new(StringComparer.OrdinalIgnoreCase);

    /// The entries for this extension, or null when not read yet (asking puts it in the queue).
    internal static List<ShellEntry>? KindSample(string ext)
    {
        if (ext.Length > 16) return null;   // not a file type, just a dot in a long name
        if (!_kinds.TryAdd(ext, null)) return _kinds[ext];
        // Background priority: a pick waits behind one read at most
        Sta().BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            try { using var s = Open(IntPtr.Zero, new[] { SampleFile(ext) }, false); _kinds[ext] = s?.Items; } catch { }
        });
        return null;
    }

    /// Reads the kinds in a folder just listed, so they are there before anyone right-clicks.
    internal static void Prefetch(IEnumerable<string> names)
    {
        foreach (var ext in names.Select(n => System.IO.Path.GetExtension(n).ToLowerInvariant()).Distinct()) KindSample(ext);
    }

    private static string SampleFile(string ext)
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DeskDrawer menu sample"), file = System.IO.Path.Combine(dir, "sample" + ext);
        System.IO.Directory.CreateDirectory(dir);
        if (System.IO.File.Exists(file)) return file;
        if (ext == ".lnk")   // an empty .lnk has no entries at all: most shortcuts point at a program
        {
            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!; var lnk = sh.CreateShortcut(file); lnk.TargetPath = SampleFile(".exe"); lnk.Save();
        }
        else System.IO.File.WriteAllBytes(file, Array.Empty<byte>());
        return file;
    }

    /// The entry with this name ("Send to", "Viber"). The last one of a name wins: OneDrive adds a "Share" of its own above Windows'.
    internal static ShellEntry? Find(List<ShellEntry> items, IReadOnlyList<string> names)
    {
        ShellEntry? found = null; List<ShellEntry>? level = items;
        foreach (var n in names)
        {
            found = level?.LastOrDefault(x => !x.Separator && string.Equals(x.Text, n, StringComparison.OrdinalIgnoreCase));
            if (found == null) return null;
            level = found.Children;
        }
        return found;
    }

    public static Session? Open(IntPtr owner, IReadOnlyList<string> paths, bool extended)
    {
        var b = Bound.Create(paths, owner); if (b == null) return null;
        var hmenu = CreatePopupMenu();
        try
        {
            // SYNCCASCADEMENU: without it Windows may fill "Send to" a moment later, so it is still blank when read here and gets left out
            b.Menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, CMF_NORMAL | CMF_SYNCCASCADEMENU | (extended ? CMF_EXTENDEDVERBS : 0));
            var s = new Session { B = b, Menu = hmenu, Owner = owner }; s.Items = Read(b, hmenu, 0); return s;
        }
        catch { DestroyMenu(hmenu); b.Dispose(); return null; }
    }

    private static List<ShellEntry> Read(Bound b, IntPtr hmenu, int depth)
    {
        var list = new List<ShellEntry>(); int n = GetMenuItemCount(hmenu);
        for (int i = 0; i < n; i++)
        {
            var mii = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(), fMask = 0x1 | 0x2 | 0x4 | 0x40 | 0x80 | 0x100 };   // state, id, submenu, string, bitmap, type
            if (!GetMenuItemInfoW(hmenu, (uint)i, true, ref mii)) continue;
            if ((mii.fType & 0x800) != 0) { if (list.Count > 0 && !list[^1].Separator) list.Add(new ShellEntry { Separator = true }); continue; }
            string text = "";
            if (mii.cch > 0)
            {
                uint len = mii.cch; var buf = Marshal.AllocHGlobal((int)(len + 2) * 2);
                try { mii.dwTypeData = buf; mii.cch = len + 1; mii.fMask = 0x40; if (GetMenuItemInfoW(hmenu, (uint)i, true, ref mii)) text = Marshal.PtrToStringUni(buf) ?? ""; }
                finally { Marshal.FreeHGlobal(buf); }
                mii.fMask = 0x1 | 0x2 | 0x4 | 0x80 | 0x100; mii.dwTypeData = IntPtr.Zero; mii.cch = 0; GetMenuItemInfoW(hmenu, (uint)i, true, ref mii);   // read the rest again (the string call overwrote the struct)
            }
            if (text.Length == 0) continue;   // owner-drawn entries carry no text we can read
            var e = new ShellEntry { Id = mii.wID, Disabled = (mii.fState & 0x3) != 0, Checked = (mii.fState & 0x8) != 0, Default = (mii.fState & 0x1000) != 0 };
            int tab = text.IndexOf('\t'); if (tab >= 0) { e.Gesture = text[(tab + 1)..]; text = text[..tab]; }
            e.Text = text.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");
            if ((long)mii.hbmpItem > 16)
            {
                try { var bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(mii.hbmpItem, IntPtr.Zero, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions()); bs.Freeze(); e.Icon = bs; } catch { }
            }
            if (mii.hSubMenu != IntPtr.Zero)
            {
                if (depth >= 3) continue;
                try { var lp = (IntPtr)(i & 0xFFFF); if (b.Menu3 != null) b.Menu3.HandleMenuMsg2(0x117, mii.hSubMenu, lp, out _); else b.Menu2?.HandleMenuMsg(0x117, mii.hSubMenu, lp); } catch { }   // WM_INITMENUPOPUP: "Send to" and "Open with" fill themselves now
                e.Children = Read(b, mii.hSubMenu, depth + 1); if (e.Children.Count == 0) continue;
            }
            list.Add(e);
        }
        while (list.Count > 0 && list[^1].Separator) list.RemoveAt(list.Count - 1);
        return list;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuStringW(IntPtr hMenu, uint item, System.Text.StringBuilder text, int max, uint flags);
    /// The names Windows itself put at the top of the menu, before anything is left out (self-test).
    internal static List<string> TopNames(IReadOnlyList<string> paths)
    {
        var names = new List<string>();
        using var b = Bound.Create(paths, IntPtr.Zero); if (b == null) return names;
        var hmenu = CreatePopupMenu();
        try
        {
            b.Menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, CMF_NORMAL);
            for (uint i = 0; i < GetMenuItemCount(hmenu); i++) { var sb = new System.Text.StringBuilder(256); if (GetMenuStringW(hmenu, i, sb, 256, 0x400) > 0) names.Add(sb.ToString().Replace("&", "").Split('\t')[0]); }
            return names;
        }
        finally { DestroyMenu(hmenu); }
    }

    internal static List<string> Probe(IReadOnlyList<string> paths, uint flags)
    {
        var outp = new List<string>();
        using var b = Bound.Create(paths, IntPtr.Zero); if (b == null) return outp;
        var hmenu = CreatePopupMenu();
        try
        {
            b.Menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, flags);
            for (uint i = 0; i < GetMenuItemCount(hmenu); i++)
            {
                var sb = new System.Text.StringBuilder(256); GetMenuStringW(hmenu, i, sb, 256, 0x400);
                if (!sb.ToString().Replace("&", "").StartsWith("Send")) continue;
                var mii = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(), fMask = 0x1 | 0x2 | 0x4 | 0x40 | 0x80 | 0x100 };
                GetMenuItemInfoW(hmenu, i, true, ref mii);
                outp.Add($"'{sb}' type {mii.fType:X} id {mii.wID} sub {mii.hSubMenu != IntPtr.Zero} menu3 {b.Menu3 != null}");
                if (mii.hSubMenu == IntPtr.Zero) continue;
                outp.Add($"before init {GetMenuItemCount(mii.hSubMenu)}");
                if (b.Menu3 != null) b.Menu3.HandleMenuMsg2(0x117, mii.hSubMenu, (IntPtr)(i & 0xFFFF), out _); else b.Menu2?.HandleMenuMsg(0x117, mii.hSubMenu, (IntPtr)(i & 0xFFFF));
                int n = GetMenuItemCount(mii.hSubMenu); outp.Add($"after init {n}");
                for (uint k = 0; k < n; k++)
                {
                    var c = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(), fMask = 0x1 | 0x2 | 0x4 | 0x40 | 0x80 | 0x100 }; GetMenuItemInfoW(mii.hSubMenu, k, true, ref c);
                    var t = new System.Text.StringBuilder(256); GetMenuStringW(mii.hSubMenu, k, t, 256, 0x400);
                    outp.Add($"[{k}] type {c.fType:X} cch {c.cch} '{t}'");
                }
            }
            return outp;
        }
        finally { DestroyMenu(hmenu); }
    }

    /// How many entries the shell would show for these files (used by the self-test; nothing is displayed).
    public static int CountItems(IReadOnlyList<string> paths, IntPtr owner)
    {
        using var b = Bound.Create(paths, owner); if (b == null) return -1;
        var hmenu = CreatePopupMenu();
        try { b.Menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, CMF_NORMAL); return GetMenuItemCount(hmenu); }
        finally { DestroyMenu(hmenu); }
    }
}
