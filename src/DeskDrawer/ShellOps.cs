using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace DeskDrawer;

/// File operations done by the Windows shell's own copy engine (FileJob), with DeskDrawer's own windows: the same Recycle Bin behaviour as File Explorer, and the same clipboard format, so copy in DeskDrawer / paste in Explorer (and back) just works.
public static partial class ShellOps
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd; public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags; public int fAnyOperationsAborted; public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_RENAMEONCOLLISION = 0x8, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_WANTNUKEWARNING = 0x4000, FOF_NOERRORUI = 0x400;

    /// Tests set this: no dialogs, no confirmations.
    public static bool Silent;
    /// Why the last operation failed, for the status bar; null when it worked or you cancelled it yourself.
    public static string? LastError;
    public static bool Cancelled;   // the last operation stopped because you said no to one of its questions (then there is no error to show)

    // IFileOperation: the copy engine File Explorer itself has used since Vista. Unlike the old SHFileOperation it is not limited to 260-character paths, it reports
    // a real error instead of a private code, and its copies, moves and deletes land in Explorer's own undo list.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperation   // every method declared, in vtable order: a missing one would shift the rest onto the wrong call
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr props);
        [PreserveSig] int SetOwnerWindow(IntPtr hwnd);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destFolder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IShellItem destFolder);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destFolder, [MarshalAs(UnmanagedType.LPWStr)] string? copyName, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IShellItem destFolder);
        [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IShellItem destFolder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
    private static readonly Guid ClsidFileOperation = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    internal static IFileOperation NewOperation() => (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOperation)!)!;

    private static bool Run(uint func, IEnumerable<string> from, string? to, ushort flags, IntPtr owner)
    {
        var list = from.ToList(); if (list.Count == 0) return true;
        bool ok = new FileJob(func, list, to, flags, owner).Run(out var error);
        LastError = error; if (!ok && error == null) Cancelled = true; return ok;
    }

    /// Windows' own sentence for an error ("Access is denied.", "The file name is too long."); the bare number only when it has none.
    internal static string Explain(int hr)
    {
        if (hr == unchecked((int)0x8007007A)) return "The name is too long.";   // what the copy engine says for a name over about 250 characters
        string? m = null; try { m = Marshal.GetExceptionForHR(hr)?.Message; } catch { }
        return string.IsNullOrWhiteSpace(m) || m.Contains("HRESULT", StringComparison.OrdinalIgnoreCase) ? $"error 0x{hr:X8}" : m.Trim();
    }

    /// Shell work on a single-threaded apartment thread (the shell wants one), waiting for the WORK. The threads are kept and used again, never ended:
    /// ending a thread that has used the shell waits for .NET's clean-up thread, which a hung add-in can block for good (Google Drive's menu add-in,
    /// 28 Dec: a paste stayed on "Working…" and a Recycle Bin restore never came back, though the files had moved).
    internal static void RunSta(Action work)
    {
        StaWorker? w; lock (_sta) _sta.TryPop(out w);
        (w ??= new StaWorker()).Run(work);
        lock (_sta) _sta.Push(w);
    }
    private static readonly Stack<StaWorker> _sta = new();   // the idle ones: never more than ran at the same time

    private sealed class StaWorker
    {
        private readonly AutoResetEvent _go = new(false), _done = new(false);   // a wait on this kind of thread still delivers calls into it
        private Action? _work;

        public StaWorker()
        {
            var t = new Thread(() => { while (true) { _go.WaitOne(); try { _work!(); } finally { _work = null; _done.Set(); } } }) { IsBackground = true, Name = "DeskDrawer shell work" };
            t.SetApartmentState(ApartmentState.STA); t.Start();
        }

        public void Run(Action work) { _work = work; _go.Set(); _done.WaitOne(); }
    }

    /// Undo for a delete: puts the items back where they were, from the Recycle Bin. Takes the newest copy of each path.
    public static bool RestoreFromRecycleBin(IEnumerable<string> paths)
    {
        var want = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase); var keys = new List<string>();
        RunSta(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!, bin = shell.NameSpace(10);   // 10 = the Recycle Bin
                var found = new Dictionary<string, (DateTime When, string Key)>(StringComparer.OrdinalIgnoreCase);
                foreach (dynamic item in bin.Items())
                {
                    string from = Path.Combine((string)bin.GetDetailsOf(item, 1), (string)item.ExtendedProperty("System.FileName"));   // column 1 = where it came from
                    if (!want.Contains(from)) continue;
                    DateTime when = item.ExtendedProperty("System.Recycle.DateDeleted") is DateTime d ? d : DateTime.MinValue;
                    if (!found.TryGetValue(from, out var old) || when >= old.When) found[from] = (when, Places.BinTag + (string)item.Path);
                }
                keys.AddRange(found.Values.Select(f => f.Key));
            }
            catch { }
        });
        int back = keys.Count == 0 ? 0 : Places.Restore(keys);
        if (back > 0 && back < want.Count) LastError = $"Restored {back:N0} of {want.Count:N0}. The others weren't restored";
        return back > 0 && back == want.Count;
    }

    public static bool Copy(IEnumerable<string> src, string destDir, IntPtr owner, bool keepBothOnCollision = false) =>
        Run(FO_COPY, src, destDir, (ushort)(FOF_ALLOWUNDO | (keepBothOnCollision ? FOF_RENAMEONCOLLISION : 0)), owner);

    public static bool Move(IEnumerable<string> src, string destDir, IntPtr owner) => Run(FO_MOVE, src, destDir, FOF_ALLOWUNDO, owner);

    /// Copy over what is already there without asking: an edited phone file going back. Errors are left to the caller to say.
    public static bool CopyReplace(string file, string destDir, IntPtr owner) => Run(FO_COPY, new[] { file }, destDir, FOF_ALLOWUNDO | FOF_NOCONFIRMATION | (ushort)FOF_NOERRORUI, owner);

    /// To the Recycle Bin (undoable). permanent = delete for good, with the shell's warning.
    public static bool Delete(IEnumerable<string> paths, IntPtr owner, bool permanent = false, bool alreadyAsked = false) =>
        Run(FO_DELETE, paths, null, permanent ? (alreadyAsked ? FOF_NOCONFIRMATION : FOF_WANTNUKEWARNING) : FOF_ALLOWUNDO, owner);

    /// Can Delete send this to the Recycle Bin? Only a disk inside this PC has one: a phone, a USB stick / SD card and a network folder or drive do not, Windows deletes there for good.
    public static bool CanRecycle(string path) => !Mtp.Is(path) && Reach.IsLocalDisk(path);

    // ---------- new items ----------

    internal static string Unique(string dir, string name, string ext)
    {
        string p = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(p) || Directory.Exists(p); i++) p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    public static string NewFolder(string dir) { string p = Unique(dir, "New folder", ""); Directory.CreateDirectory(p); return p; }
    public static string NewTextFile(string dir) { string p = Unique(dir, "New Text Document", ".txt"); File.WriteAllBytes(p, Array.Empty<byte>()); return p; }

    // ---------- clipboard (File Explorer's format: a file drop list plus "Preferred DropEffect") ----------

    public static void SetClipboard(IEnumerable<string> paths, bool cut)
    {
        var sc = new StringCollection(); foreach (var p in paths) sc.Add(p);
        if (sc.Count == 0) return;
        var data = new DataObject();
        if (paths.Any(Mtp.Is)) data.SetData(Mtp.Format, string.Join('\n', paths)); else data.SetFileDropList(sc);   // a phone's items have no path File Explorer could use
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));   // 2 = move, 5 = copy
        Put(data);
    }

    // The self-test uses a clipboard of its own: the real one belongs to the person at the PC, and any program can write to it or hold it open mid-check.
    internal static bool OwnClipboard;
    internal static long HeldUntil;   // own clipboard only: "another program has it open" until this Environment.TickCount64
    private static DataObject? _own; private static uint _ownNumber;
    private static bool Held => Environment.TickCount64 < HeldUntil;

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    /// Changes whenever anything writes to the clipboard.
    internal static uint ClipboardNumber => OwnClipboard ? _ownNumber : GetClipboardSequenceNumber();
    /// Are there files on the clipboard? Answers even while another program has it open (reading it does not).
    internal static bool ClipboardHasFiles => OwnClipboard ? _own != null : IsClipboardFormatAvailable(15 /* CF_HDROP */) || IsClipboardFormatAvailable((uint)DataFormats.GetDataFormat(Mtp.Format).Id);

    /// Null empties it. Throws when another program keeps it open.
    internal static void Put(DataObject? data)
    {
        if (!OwnClipboard) { if (data == null) Clipboard.Clear(); else Clipboard.SetDataObject(data, true); return; }
        if (Held) throw new ExternalException("the clipboard is held (self-test)");
        _own = data; _ownNumber++;
    }

    public static (List<string> Paths, bool Cut)? ReadClipboard()
    {
        try
        {
            var d = OwnClipboard ? (Held ? null : _own) : Clipboard.GetDataObject();
            if (d == null || !(d.GetDataPresent(DataFormats.FileDrop) || d.GetDataPresent(Mtp.Format))) return null;
            var paths = (d.GetData(Mtp.Format) as string)?.Split('\n').ToList() ?? (d.GetData(DataFormats.FileDrop) as string[])?.ToList(); if (paths == null || paths.Count == 0) return null;
            bool cut = false;
            if (d.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4) { var b = new byte[4]; ms.Position = 0; ms.Read(b, 0, 4); cut = (BitConverter.ToInt32(b) & 2) != 0; }
            return (paths, cut);
        }
        catch { return null; }
    }

    // ---------- shell verbs ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd; public string lpVerb; public string lpFile; public string? lpParameters; public string? lpDirectory;
        public int nShow; public IntPtr hInstApp; public IntPtr lpIDList; public string? lpClass; public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    public static void Properties(string path, IntPtr owner)
    {
        var i = new SHELLEXECUTEINFO { fMask = 0x0C /* SEE_MASK_INVOKEIDLIST */, hwnd = owner, lpVerb = "properties", lpFile = path, nShow = 1 };
        i.cbSize = Marshal.SizeOf(i); ShellExecuteEx(ref i);
    }

}
