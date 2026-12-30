using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeskDrawer;

/// The two interfaces the copy engine calls back on (shell items as raw pointers: most are never looked at).
[ComImport, ComVisible(true), Guid("0C9FB851-E5C9-43EB-A370-F0677B13874C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOperationsProgressDialog
{
    [PreserveSig] int StartProgressDialog(IntPtr parent, uint flags); [PreserveSig] int StopProgressDialog(); [PreserveSig] int SetOperation(uint action); [PreserveSig] int SetMode(uint mode);
    [PreserveSig] int UpdateProgress(ulong points, ulong pointsTotal, ulong size, ulong sizeTotal, ulong items, ulong itemsTotal); [PreserveSig] int UpdateLocations(IntPtr source, IntPtr target, IntPtr item);
    [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer(); [PreserveSig] int GetMilliseconds(out ulong elapsed, out ulong remaining); [PreserveSig] int GetOperationStatus(out uint status);
}

[ComImport, ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations(); [PreserveSig] int FinishOperations(int hr);
    [PreserveSig] int PreRenameItem(uint f, IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostRenameItem(uint f, IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IntPtr made);
    [PreserveSig] int PreMoveItem(uint f, IntPtr item, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostMoveItem(uint f, IntPtr item, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IntPtr made);
    [PreserveSig] int PreCopyItem(uint f, IntPtr item, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostCopyItem(uint f, IntPtr item, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IntPtr made);
    [PreserveSig] int PreDeleteItem(uint f, IntPtr item); [PreserveSig] int PostDeleteItem(uint f, IntPtr item, int hr, IntPtr made);
    [PreserveSig] int PreNewItem(uint f, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostNewItem(uint f, IntPtr dest, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int hr, IntPtr made);
    [PreserveSig] int UpdateProgress(uint total, uint soFar); [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer();
}

/// One copy, move or delete: Windows' own copy engine (long paths, admin folders, the Recycle Bin, the phone), but none of its windows. The engine is told to ask
/// nothing, which by itself would mean "yes to everything" - so every question is asked here before it starts, it is never let onto a file that is already there
/// (a replacement is copied beside the old file and swapped in only when complete: the engine's own replace deletes the old one first, and a cancel then leaves neither),
/// and what could not be done is listed afterwards with "Try again".
internal sealed class FileJob : IOperationsProgressDialog, IFileOperationProgressSink
{
    internal enum Choice { Replace, Skip, KeepBoth, Cancel }

    private sealed record Step(string From, string? Dir, string? NewName = null, string? Replaces = null);
    private sealed record Fail(string From, Step? Retry, int Hr);
    private sealed record Info(string Path, bool Dir, long Size, DateTime Modified);
    private sealed record Clash(Info From, string Dir, Info There, bool CanReplace);

    private const uint FOF_RENAMEONCOLLISION = 0x8, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000;
    private const uint FOFX_SHOWELEVATIONPROMPT = 0x40000, FOFX_RECYCLEONDELETE = 0x80000, FOFX_ADDUNDORECORD = 0x20000000;
    private const int Ok = 0, Refused = unchecked((int)0x80004004) /* E_ABORT */, Cancelled = unchecked((int)0x800704C7), CancelledCopy = unchecked((int)0x80270000);

    private readonly uint _func; private readonly List<string> _from; private readonly string? _to; private ushort _flags; private readonly IntPtr _owner;
    private bool Deleting => _func == 3;
    private bool Moving => _func == 1;
    private bool Recycling => Deleting && (_flags & FOF_ALLOWUNDO) != 0;

    // what the window shows, written by the engine's thread
    internal volatile string Current = "", Heading = "";
    internal long Bytes, BytesTotal, Points, PointsTotal, Items, ItemsTotal;
    internal volatile bool CancelAsked;

    private Dispatcher? _ui;             // null: no windows can be shown (a test, or the caller is the window thread itself, which would deadlock)
    private JobWindow? _window;
    private readonly List<Fail> _fails = new();
    private readonly Dictionary<string, Step> _swaps = new(StringComparer.OrdinalIgnoreCase);   // temporary name -> the step whose old file it replaces
    private readonly List<(string From, string To)> _merged = new();   // source folders a move takes apart: removed once empty
    private string? _refused, _error;
    private bool _cancelled;

    internal FileJob(uint func, List<string> from, string? to, ushort flags, IntPtr owner) { _func = func; _from = from; _to = to?.TrimEnd('\\') is { } t && t.EndsWith(':') ? t + "\\" : to?.TrimEnd('\\'); _flags = flags; _owner = owner; }

    /// Runs the job and waits for it. false = cancelled or not everything was done; error = why, in words (null when you cancelled it yourself).
    internal bool Run(out string? error)
    {
        var ui = Application.Current?.Dispatcher; _ui = ui == null || ui.CheckAccess() ? null : ui;
        bool ok = false;
        var names = Deleting ? _from.Take(5).Select(WasAt).ToList() : null;   // read now: the bin's records go with the items
        void Work()
        {
            try { ok = Do(); }
            catch (Exception ex) { _error = "Windows couldn't finish that: " + ShellOps.Explain(ex.HResult < 0 ? ex.HResult : unchecked((int)0x80004005)); }
            finally
            {
                if (Deleting && _engineRan && !CheckGone()) ok = false;
                Ui(() => _window?.Finish());
            }
        }
        // the shell's file engine wants a single-threaded apartment; callers are on a pool thread (RunOp) or a test's own
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) Work();
        else ShellOps.RunSta(Work);
        error = _cancelled ? null : _error;
        if (names != null) Note(names, ok, error);
        return ok;
    }

    private bool Do()
    {
        Heading = Title();
        if (!Prepare(out var steps)) return false;
        if (_forGood.Count > 0)
        {   // the ones the bin has no room for, as you just agreed: these first, the rest to the bin as asked
            var keep = _flags; _flags = 0;
            bool done = Engine(_forGood.Select(p => new Step(p, null)).ToList()) && !_cancelled && _fails.Count == 0;
            _flags = keep;
            if (!done) { if (_fails.Count > 0) _error ??= Summary(Failures()); return false; }
        }
        bool retried = false;
        while (steps.Count > 0)
        {
            if (!Engine(steps)) return false;
            if (_cancelled || _fails.Count == 0) break;
            var fails = Failures();
            if ((_flags & FOF_NOERRORUI) != 0 || !AskRetry(fails)) break;   // CopyReplace: its caller says what went wrong
            steps = fails.Select(f => f.Retry).OfType<Step>().Distinct().ToList(); _fails.Clear(); retried = true;
        }
        if (Moving && !_cancelled)
        {
            if (retried) _merged.AddRange(_from.Where(Directory.Exists).Select(f => (f, Join(_to!, Leaf(f)))));   // a folder that stayed behind for one held file, moved on the second try
            foreach (var (from, to) in _merged) PruneEmpty(from, to);
        }
        if (_fails.Count > 0) _error ??= Summary(Failures());
        if (_forGood.Count > 0) _error ??= $"Deleted {(_forGood.Count == 1 ? "“" + Leaf(_forGood[0]) + "”" : $"{_forGood.Count:N0} items")} for good: {_whyForGood}";   // so nothing says Ctrl+Z brings it back
        if (_refused != null) _error = $"“{Leaf(_refused)}” appeared there while this was running, so it stopped and nothing was replaced. Try again";
        if (_refused != null) Tell(Heading, _error!);
        return !_cancelled && _refused == null && _error == null && _fails.Count == 0;
    }

    // ---------- the questions, all asked before anything is touched ----------

    private bool Prepare(out List<Step> steps)
    {
        steps = new();
        if (Deleting)
        {
            steps.AddRange(_from.Select(p => new Step(p, null)));
            bool off = false;
            if (Recycling && _from.Where(p => { bool fits = FitsBin(p, out var o); off |= o; return !fits; }).ToList() is { Count: > 0 } big)
            {
                string what = big.Count == 1 ? $"“{Leaf(big[0])}” is" : $"{big.Count:N0} items are";
                if (off) { what = big.Count == 1 ? $"The Recycle Bin is off for “{Leaf(big[0])}”." : $"The Recycle Bin is off for {big.Count:N0} items."; _whyForGood = "the Recycle Bin is off for that drive"; }
                else what += " too big for the Recycle Bin.";
                if (ShellOps.Silent || !Confirm($"{what} Delete {(big.Count == 1 ? "it" : "them")} for good?", "Ctrl+Z can't bring " + (big.Count == 1 ? "it" : "them") + " back.", "Delete")) { _cancelled = true; return false; }
                _forGood.AddRange(big); steps.RemoveAll(s => big.Contains(s.From));
                return true;   // (that was the question for this delete)
            }
            bool ask = Recycling ? !ShellOps.Silent && RecycleWantsConfirm() : (_flags & FOF_NOCONFIRMATION) == 0 && !ShellOps.Silent;
            // a delete asked as permanent highlights Delete, as Windows does: with Cancel bright, Enter cancelled and it looked as if nothing happened (28 Dec)
            return !ask || Confirm(Recycling ? $"Move {What()} to the Recycle Bin?" : $"Delete {What()} for good?", Recycling ? null : "Ctrl+Z can't bring it back.", Recycling ? "Recycle" : "Delete", Recycling ? 0 : 1);
        }
        foreach (var f in _from)
            if (Within(_to!, f) && Look(f) is { Dir: true })
            {
                _error = $"You can't {(Moving ? "move" : "copy")} the folder “{Leaf(f)}” into itself"; Tell(Heading, _error); return false;
            }
        if ((_flags & FOF_RENAMEONCOLLISION) != 0) { steps.AddRange(_from.Select(p => new Step(p, _to))); return true; }   // "keep both" asked for up front: the engine names the copies itself

        var clashes = new List<Clash>(); var claimed = new Dictionary<string, Info>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in _from)
            if (!Plan(f, _to!, steps, clashes, claimed)) return false;

        return Settle(clashes, steps, claimed);
    }

    /// One answer per name that is taken; false = Cancel.
    private bool Settle(List<Clash> clashes, List<Step> steps, Dictionary<string, Info> claimed)
    {
        bool replaceAll = (_flags & FOF_NOCONFIRMATION) != 0;   // CopyReplace: an edited phone file going back over itself
        (Choice C, bool All)? same = null;
        for (int i = 0; i < clashes.Count; i++)
        {
            var c = clashes[i];
            var (choice, all) = replaceAll && c.CanReplace ? (Choice.Replace, false)
                : same is { } s && (s.C != Choice.Replace || c.CanReplace) ? s : AskClash(c, clashes.Count - i - 1);
            if (all) same = (choice, true);
            if (choice == Choice.Cancel) { _cancelled = true; return false; }
            if (choice == Choice.Replace && c.CanReplace)
                steps.Add(new Step(c.From.Path, c.Dir, Mtp.Is(c.There.Path) ? null : "~dd" + Guid.NewGuid().ToString("N")[..10] + ".tmp", c.There.Path));
            else if (choice == Choice.KeepBoth)
            {
                var name = FreeName(c.Dir, Leaf(c.From.Path), c.From.Dir, " (", ")", 2, claimed); claimed[Join(c.Dir, name)] = c.From;
                steps.Add(new Step(c.From.Path, c.Dir, name));
            }
        }
        return true;
    }

    /// What one source becomes: itself when the name is free, its contents one by one when a folder of that name is there (as Windows merges them), a question when a file is in the way.
    private bool Plan(string src, string dir, List<Step> steps, List<Clash> clashes, Dictionary<string, Info> claimed)
    {
        if (Look(src) is not { } from) { _error = $"Can't find “{Leaf(src)}”. It may have been moved or deleted."; return false; }
        string name = Leaf(src), target = Join(dir, name);
        if (string.Equals(src.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase))
        {
            if (!Moving) steps.Add(new Step(src, dir, FreeName(dir, name, from.Dir, " - Copy", "", 1, claimed)));
            return true;
        }
        var there = Look(target);
        bool real = there != null;
        if (!real) claimed.TryGetValue(target, out there);   // two items of this very job landing on one name
        if (there == null) { claimed[target] = from; steps.Add(new Step(src, dir)); return true; }
        if (from.Dir && there.Dir && real && !IsLink(src) && !IsLink(target))
        {
            List<string> inside;
            try { inside = Children(src); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _error = $"Can't look inside “{name}”: {ex.Message}"; Tell(Heading, _error); return false; }
            foreach (var c in inside) if (!Plan(c, target, steps, clashes, claimed)) return false;
            if (Moving && !Mtp.Is(src)) _merged.Add((src, target));
            return true;
        }
        // two of your own files landing on one name can't "replace" in a move: the first would be gone for good
        clashes.Add(new Clash(from, dir, there with { Path = target }, !from.Dir && !there.Dir && (real || !Moving)));
        return true;
    }

    private readonly Dictionary<string, List<Mtp.Item>> _phone = new(StringComparer.OrdinalIgnoreCase);   // a phone answers slowly: each folder is read once
    private List<Mtp.Item> Phone(string dir) { if (!_phone.TryGetValue(dir, out var l)) _phone[dir] = l = Mtp.Read(dir); return l; }

    private Info? Look(string path)
    {
        if (Mtp.Is(path))
        {
            if (Mtp.Parent(path) is not { } parent) return new Info(path, true, 0, default);
            return Phone(parent).FirstOrDefault(i => string.Equals(i.Name, Mtp.Leaf(path), StringComparison.OrdinalIgnoreCase)) is { } x ? new Info(path, x.IsDir, x.Size, x.Modified) : null;
        }
        try
        {
            var f = new FileInfo(path); if (f.Exists) return new Info(path, false, f.Length, f.LastWriteTime);
            return Directory.Exists(path) ? new Info(path, true, 0, Directory.GetLastWriteTime(path)) : null;
        }
        catch { return null; }
    }

    private List<string> Children(string dir) => Mtp.Is(dir) ? Phone(dir).Select(i => dir + "\\" + i.Name).ToList()
        : Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToList();

    private static bool IsLink(string path) { if (Mtp.Is(path)) return false; try { return new DirectoryInfo(path).LinkTarget != null; } catch { return true; } }   // a junction is moved as itself, never walked into
    private static string Leaf(string path) => Mtp.Is(path) ? Mtp.Leaf(path) : Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;
    /// The name a person knows: a bin item is called $R1A2B3C.txt on disk.
    private static string Shown(string path) => Places.IsBinItem(path) && CameFrom(path[Places.BinTag.Length..]) is { } was ? Path.GetFileName(was) : Leaf(path);
    private static string Join(string dir, string name) => dir.TrimEnd('\\') + "\\" + name;
    private static bool Within(string inner, string outer) => (inner.TrimEnd('\\') + "\\").StartsWith(outer.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private string FreeName(string dir, string name, bool isDir, string open, string close, int first, Dictionary<string, Info> claimed)
    {
        string ext = isDir ? "" : Path.GetExtension(name), stem = name[..^ext.Length];
        for (int i = first; ; i++)
        {
            string tail = close.Length == 0 ? open + (i > 1 ? $" ({i})" : "") + ext : open + i + close + ext;
            string n = stem[..Math.Min(stem.Length, Math.Max(1, 250 - tail.Length))] + tail;   // Windows' copy engine fails on longer names (measured: 251 works as it is, 255 never)
            if (Look(Join(dir, n)) == null && !claimed.ContainsKey(Join(dir, n))) return n;
        }
    }

    private readonly List<string> _forGood = new();
    private string _whyForGood = "too big for the Recycle Bin";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, System.Text.StringBuilder name, int size);

    /// Would the Recycle Bin take it? From the bin's own limit for that drive; a folder is added up for a moment at most (past that, the engine's own question stands guard).
    internal static bool FitsBin(string path, out bool off)
    {
        off = false;
        try
        {
            var name = new System.Text.StringBuilder(64);
            if (Mtp.Is(path) || Path.GetPathRoot(path) is not { Length: > 0 } root || !GetVolumeNameForVolumeMountPointW(root.TrimEnd('\\') + "\\", name, 64)) return true;
            string id = name.ToString(); id = id[id.IndexOf('{')..(id.IndexOf('}') + 1)];
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + id);
            if (key == null) return true;
            if (key.GetValue("NukeOnDelete") is int n && n != 0) { off = true; return false; }
            if (key.GetValue("MaxCapacity") is not int mb) return true;
            long room = mb * (1L << 20), total = 0;
            if (File.Exists(path)) return new FileInfo(path).Length <= room;
            var took = System.Diagnostics.Stopwatch.StartNew();
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                if ((total += f.Length) > room) return false;
                if (took.ElapsedMilliseconds > 300) break;
            }
            return true;
        }
        catch { return true; }
    }

    private string What() => _from.Count == 1 ? "“" + Shown(_from[0]) + "”" : $"{_from.Count:N0} items";
    private string Title() => Recycling ? $"Moving {What()} to the Recycle Bin" : Deleting ? $"Deleting {What()}"
        : $"{(Moving ? "Moving" : "Copying")} {What()} to {(_to is { } t ? Leaf(t) : "")}";

    // ---------- the engine ----------

    private bool Engine(List<Step> steps)
    {
        _swaps.Clear(); _refused = null;
        bool swapping = steps.Any(s => s.Replaces != null);
        uint f = FOF_NOCONFIRMMKDIR | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOFX_SHOWELEVATIONPROMPT | (uint)(_flags & FOF_RENAMEONCOLLISION);
        if (!swapping) f |= FOFX_ADDUNDORECORD;   // Explorer's undo would record the temporary names
        if (Recycling) f |= FOFX_RECYCLEONDELETE | FOF_ALLOWUNDO | FOF_WANTNUKEWARNING;   // told not to ask, the engine deletes for good what the bin can't take, silently; this keeps that one question
        ShellOps.IFileOperation? op = null; IntPtr dialog = IntPtr.Zero, sink = IntPtr.Zero;
        int hr = 0; bool aborted = false;
        try
        {
            op = ShellOps.NewOperation();
            Check(op.SetOperationFlags(f)); if (_owner != IntPtr.Zero) op.SetOwnerWindow(_owner);
            dialog = Marshal.GetComInterfaceForObject(this, typeof(IOperationsProgressDialog)); sink = Marshal.GetComInterfaceForObject(this, typeof(IFileOperationProgressSink));
            Check(op.SetProgressDialog(dialog)); Check(op.Advise(sink, out _));   // without these two there is neither the guard nor the window: don't start
            var dirs = new Dictionary<string, IShellItem>(StringComparer.OrdinalIgnoreCase);
            var find = new Mtp.Opener();   // the bin and each phone folder are listed once per job, not once per item
            foreach (var s in steps)
            {
                var item = find.Open(s.From, out hr); if (item == null || hr < 0) { _error = $"Can't find “{Leaf(s.From)}”. It may have been moved or deleted."; if (Deleting) Tell(Heading, _error); return false; }   // nothing has been done yet: the whole job is refused, not half of it
                IShellItem? dest = null;
                if (s.Dir != null && !dirs.TryGetValue(s.Dir, out dest))
                {
                    dest = Mtp.Open(s.Dir, out hr); if (dest == null || hr < 0) { _error = $"Can't find “{Leaf(s.Dir)}”. It may have been moved or deleted."; return false; }
                    dirs[s.Dir] = dest;
                }
                if (s.Replaces != null && s.NewName != null) _swaps[s.NewName] = s;
                Check(Deleting ? op.DeleteItem(item, IntPtr.Zero) : Moving ? op.MoveItem(item, dest!, s.NewName, IntPtr.Zero) : op.CopyItem(item, dest!, s.NewName, IntPtr.Zero));
            }
            Watch();
            _engineRan = true;
            hr = op.PerformOperations(); op.GetAnyOperationsAborted(out aborted);
            _finished = true;
        }
        catch (COMException ex) { hr = ex.HResult; }
        finally
        {
            if (op != null) Marshal.FinalReleaseComObject(op);
            if (dialog != IntPtr.Zero) Marshal.Release(dialog);
            if (sink != IntPtr.Zero) Marshal.Release(sink);
            Leftovers();
        }
        if (CancelAsked || hr == Cancelled || hr == CancelledCopy) _cancelled = true;
        else if (hr < 0 && _refused == null && _fails.Count == 0) { _error = "Windows couldn't finish that: " + ShellOps.Explain(hr); Tell(Heading, _error); return false; }
        else if (aborted && _refused == null && _fails.Count == 0) _cancelled = true;   // stopped at Windows' administrator prompt
        return true;
    }

    private static void Check(int hr) { if (hr < 0) throw new COMException(null, hr); }

    // ---------- after a delete: is it really gone, and a line about it ----------

    private bool _engineRan;

    /// Looks on disk for what was to be deleted, and says so when something is still there. What left the bin also loses the bin's record of it
    /// ($I): Windows' engine leaves that behind, thousands of them had piled up. false = something is still there.
    private bool CheckGone()
    {
        var left = new List<string>();
        foreach (var p in _from)
        {
            if (Mtp.Is(p)) continue;   // on a phone: there is no file on disk to look at
            var real = Places.IsBinItem(p) ? p[Places.BinTag.Length..] : p;
            if (File.Exists(real) || Directory.Exists(real)) left.Add(p);
            else if (Places.IsBinItem(p) && Path.GetFileName(real).StartsWith("$R", StringComparison.OrdinalIgnoreCase)) try { File.Delete(Record(real)); } catch { }
        }
        if (left.Count == 0) return true;
        if (CancelAsked || _fails.Count > 0) return false;   // you stopped it, or each failure has been named already
        _cancelled = false;
        _error = left.Count == 1 ? $"“{Leaf(WasAt(left[0]))}” was not deleted. It is still there." : $"{left.Count:N0} items were not deleted. They are still there.";
        Tell(Heading, _error);
        return false;
    }

    /// A bin item by the path it was deleted from; anything else as it is.
    private static string WasAt(string p)
    {
        if (Places.IsBinItem(p)) try { var b = File.ReadAllBytes(Record(p[Places.BinTag.Length..])); return System.Text.Encoding.Unicode.GetString(b, 28, b.Length - 28).TrimEnd('\0'); } catch { }
        return p;
    }

    /// One line per delete, so "it did nothing" can be looked up afterwards: deletes.log beside the settings, on this PC only.
    private void Note(List<string> names, bool ok, string? error)
    {
        try
        {
            string log = Path.Combine(Settings.Folder, "deletes.log");
            if (new FileInfo(log) is { Exists: true, Length: > 256 << 10 }) File.Move(log, log + ".old", true);
            string how = !Deleting ? "" : Recycling ? "to the bin" : "for good", what = ok ? "done" : _cancelled ? "cancelled" : "NOT DONE: " + (error ?? "stopped");
            File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {how}  {_from.Count} item(s)  {what}  {string.Join(" | ", names)}\r\n");
        }
        catch { }
    }

    // ---------- replacing: the new file arrives beside the old one, then takes its name in one step ----------

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileExW(string from, string to, uint flags);
    private static string Long(string p) => p.Length < 240 || p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p[2..] : @"\\?\" + p;

    private void Swap(Step s)
    {
        string temp = Join(s.Dir!, s.NewName!), target = s.Replaces!;
        if (!File.Exists(temp)) return;
        int why = 0; FileAttributes? was = null;
        try { var a = File.GetAttributes(target); if ((a & FileAttributes.ReadOnly) != 0) { was = a; File.SetAttributes(target, a & ~FileAttributes.ReadOnly); } } catch { }
        if (MoveFileExW(Long(temp), Long(target), 1 /* REPLACE_EXISTING */ | 8 /* WRITE_THROUGH */)) return;
        why = Marshal.GetLastWin32Error();
        if (why == 5) try { using var _ = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None); } catch (IOException) { why = 32; /* open elsewhere */ } catch { }
        if (was is { } w) try { File.SetAttributes(target, w); } catch { }
        Back(s);
        _fails.Add(new Fail(s.From, s, unchecked((int)(0x80070000 | (uint)why))));
    }

    /// A temporary file that could not take over: a moved one goes back where it came from (it may be the only copy), a copy is thrown away.
    private void Back(Step s)
    {
        string temp = Join(s.Dir!, s.NewName!), home = Places.IsBinItem(s.From) ? s.From[Places.BinTag.Length..] : s.From;
        try
        {
            if (!File.Exists(temp)) return;
            if (!Moving || Mtp.Is(home) || File.Exists(home)) { File.SetAttributes(temp, FileAttributes.Normal); File.Delete(temp); }
            else if (!MoveFileExW(Long(temp), Long(home), 2 /* COPY_ALLOWED */)) _error = $"“{Leaf(s.Replaces!)}” could not be put back; it is at {temp}";
        }
        catch (Exception ex) { _error = $"“{Leaf(s.From)}”: {ex.Message}"; }
    }

    private void Leftovers() { foreach (var s in _swaps.Values) if (s.Dir != null && !Mtp.Is(s.Dir)) Back(s); }

    private static void PruneEmpty(string from, string to)
    {
        try
        {
            if (!Directory.Exists(from) || !Directory.Exists(to) || IsLink(from)) return;
            foreach (var d in Directory.GetDirectories(from)) PruneEmpty(d, Join(to, Path.GetFileName(d)));
            if (Directory.EnumerateFileSystemEntries(from).Any()) return;
            var a = File.GetAttributes(from); if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(from, a & ~FileAttributes.ReadOnly);
            Directory.Delete(from);   // not recursive: it can only ever remove an empty folder
        }
        catch { }
    }

    // ---------- what the engine tells ----------

    private static string? Name(IntPtr item, uint kind)
    {
        if (item == IntPtr.Zero) return null;
        try { var i = (IShellItem)Marshal.GetObjectForIUnknown(item); return i.GetDisplayName(kind, out var n) >= 0 ? n : null; } catch { return null; }
    }
    private static string? DiskPath(IntPtr item) => Name(item, 0x80058000);   // SIGDN_FILESYSPATH; null for a phone's items

    public int StartProgressDialog(IntPtr parent, uint flags) => Ok;
    public int StopProgressDialog() => Ok;
    public int SetOperation(uint action) => Ok;
    public int SetMode(uint mode) => Ok;
    int IOperationsProgressDialog.UpdateProgress(ulong points, ulong pointsTotal, ulong size, ulong sizeTotal, ulong items, ulong itemsTotal)
    {
        Points = (long)points; PointsTotal = (long)pointsTotal; Bytes = (long)size; BytesTotal = (long)sizeTotal; Items = (long)items; ItemsTotal = (long)itemsTotal; return Ok;
    }
    public int UpdateLocations(IntPtr source, IntPtr target, IntPtr item) => Ok;
    public int ResetTimer() => Ok;
    public int PauseTimer() => Ok;
    public int ResumeTimer() => Ok;
    public int GetMilliseconds(out ulong elapsed, out ulong remaining) { elapsed = remaining = 0; return Ok; }
    public int GetOperationStatus(out uint status) { status = CancelAsked ? 3u /* PDOPS_CANCELLED */ : 1u /* RUNNING */; return Ok; }

    public int StartOperations() => Ok;
    public int FinishOperations(int hr) => Ok;
    public int PreRenameItem(uint f, IntPtr item, string? name) => Ok;
    public int PostRenameItem(uint f, IntPtr item, string? name, int hr, IntPtr made) => Ok;
    public int PreNewItem(uint f, IntPtr dest, string? name) => Ok;
    public int PostNewItem(uint f, IntPtr dest, string? name, string? template, uint attributes, int hr, IntPtr made) => Ok;
    int IFileOperationProgressSink.UpdateProgress(uint total, uint soFar) => Ok;

    public int PreMoveItem(uint f, IntPtr item, IntPtr dest, string? name) => Before(item, dest, name);
    public int PreCopyItem(uint f, IntPtr item, IntPtr dest, string? name) => Before(item, dest, name);
    public int PreDeleteItem(uint f, IntPtr item) => Before(item, IntPtr.Zero, null);
    public int PostMoveItem(uint f, IntPtr item, IntPtr dest, string? name, int hr, IntPtr made) => After(item, dest, name, hr);
    public int PostCopyItem(uint f, IntPtr item, IntPtr dest, string? name, int hr, IntPtr made) => After(item, dest, name, hr);
    public int PostDeleteItem(uint f, IntPtr item, int hr, IntPtr made) => After(item, IntPtr.Zero, null, hr);

    /// Refusing here stops the whole job. The engine must never write onto a file that exists: by now every clash has its own answer, so one here appeared since.
    private int Before(IntPtr item, IntPtr dest, string? name)
    {
        if (name is { Length: 0 }) name = null;   // the engine says "" for "keeps its name"
        if (CancelAsked) return CancelledCopy;
        Current = Name(item, 0 /* as shown */) ?? Current;
        if (dest == IntPtr.Zero || (_flags & FOF_RENAMEONCOLLISION) != 0) return Ok;
        if (DiskPath(dest) is { } d && (name ?? Name(item, 0x80018001 /* its real file name */)) is { } n && File.Exists(Join(d, n))) { _refused = Join(d, n); return Refused; }
        return Ok;
    }

    private int After(IntPtr item, IntPtr dest, string? name, int hr)
    {
        if (name is { Length: 0 }) name = null;
        if (name != null && _swaps.TryGetValue(name, out var swap) && swap.Dir != null && !Mtp.Is(swap.Dir))
        {
            if (hr >= 0) { Swap(swap); return Ok; }
        }
        if (hr >= 0 || hr == CancelledCopy || hr == Cancelled) { if (hr < 0) _cancelled = true; return Ok; }
        if (_refused != null && hr == Refused) return Ok;
        string? from = DiskPath(item), dir = DiskPath(dest), leaf = from != null ? Leaf(from) : Name(item, 0);
        Step? retry = null;
        if (from != null && (Deleting || dir != null)) retry = new Step(from, Deleting ? null : dir, name, name != null && _swaps.TryGetValue(name, out var s) ? s.Replaces : null);
        else if (_from.Where(x => string.Equals(Leaf(x), leaf, StringComparison.OrdinalIgnoreCase)).Take(2).ToList() is [var only]) retry = new Step(only, Deleting ? null : _to);
        _fails.Add(new Fail(from ?? leaf ?? "an item", retry, hr));
        return Ok;
    }

    /// The failures worth naming: a folder that failed because of something in it is not listed beside it.
    private List<Fail> Failures() => _fails.Where(f => !_fails.Any(o => o != f && !string.Equals(o.From, f.From, StringComparison.OrdinalIgnoreCase) && Within(o.From, f.From))).ToList();

    internal static string Why(int hr) => unchecked((uint)hr) switch
    {
        0x80270027 or 0x80270028 or 0x80070020 or 0x80070021 => "It's open in another program",
        0x80270021 or 0x80270022 or 0x80070005 => "You don't have permission",
        0x80270032 or 0x80270033 or 0x80070070 => "There isn't enough space",
        0x8027000D or 0x800700DF => "It's too big for that drive",
        0x80270023 or 0x80270024 or 0x80070002 or 0x80070003 => "It's no longer there",
        0x8027001D or 0x8027001E or 0x800700CE => "The path is too long",
        0x80270003 => "The source and destination are the same",
        _ => ShellOps.Explain(hr),
    };

    private string Summary(List<Fail> fails) => fails.Count == 1 ? $"Couldn't {Verb()} “{Leaf(fails[0].From)}”: {Why(fails[0].Hr)}" : $"Couldn't {Verb()} {fails.Count:N0} items";
    private string Verb() => Deleting ? "delete" : Moving ? "move" : "copy";

    // ---------- windows ----------

    private void Ui(Action a) { if (_ui != null && !_ui.HasShutdownStarted) _ui.BeginInvoke(a); }

    private JobWindow Window() => _window is { Shut: false } ? _window : _window = new JobWindow(_owner, Deleting ? "Delete" : Moving ? "Move" : "Copy");

    private T Ask<T>(Func<JobWindow, Task<T>> show, T closed)
    {
        if (_ui == null || _ui.HasShutdownStarted) return closed;
        return _ui.InvokeAsync(() => show(Window())).Task.Unwrap().GetAwaiter().GetResult();
    }

    /// The progress window appears only when the job is still going after a moment and has a way to go: a quick copy shows nothing at all.
    private void Watch()
    {
        _finished = false; int run = ++_run;
        Ui(async () =>
        {
            if (_window is { IsVisible: true })
            {   // a question was just up: the same window goes on to progress, unless the job is over in a blink (it then just closes)
                await Task.Delay(250);
                if (_window.Shut) CancelAsked = true;   // closed right after the answer: stop
                else if (!_finished && run == _run) _window.Progress(this);
                return;
            }
            await Task.Delay(600);
            while (!_finished && run == _run && PointsTotal > 0 && Points * 4 > PointsTotal * 3) await Task.Delay(400);   // nearly there: rather finish than flash a window
            if (!_finished && run == _run) Window().Progress(this);
        });
    }
    private volatile bool _finished; private volatile int _run;

    private (Choice, bool) AskClash(Clash c, int more)
    {
        if (ShellOps.Silent) return (Choice.Replace, true);
        var (b, all) = Ask(w =>
        {
            string Line(Info i, Info other) => (i.Dir ? "Folder" : FileEntry.FormatSize(i.Size)) + (i.Modified == default ? "" : $"  ·  {i.Modified:g}")
                + (i.Dir || other.Dir || i.Modified == default || other.Modified == default ? "" : Math.Abs((i.Modified - other.Modified).TotalSeconds) < 2 ? i.Size == other.Size ? "  (same size and date)" : "" : i.Modified > other.Modified ? "  (newer)" : "");
            var body = new Grid(); body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); body.ColumnDefinitions.Add(new ColumnDefinition());
            void Row(int r, string label, string value)
            {
                body.RowDefinitions.Add(new RowDefinition());
                var a = JobWindow.Text(13, "FgDim"); a.Text = label; a.Margin = new Thickness(0, 2, 14, 2);
                var v = JobWindow.Text(13, "Fg"); v.Text = value; v.Margin = new Thickness(0, 2, 0, 2); v.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(a, r); Grid.SetRow(v, r); Grid.SetColumn(v, 1); body.Children.Add(a); body.Children.Add(v);
            }
            Row(0, Moving ? "Moving" : "Copying", Line(c.From, c.There)); Row(1, "Already there", Line(c.There, c.From));
            body.ToolTip = $"From: {c.From.Path}\nThere: {c.There.Path}";
            var labels = c.CanReplace ? new[] { "Cancel", "Keep both", "Skip", "Replace" } : new[] { "Cancel", "Keep both", "Skip" };
            // the button with the keyboard is Skip: a stray Enter must not replace anything
            return w.Ask($"“{Leaf(c.There.Path)}” is already in {Leaf(c.Dir)}", body, labels, 2, 0, more > 0 ? $"Do the same for the other {more:N0}" : null);
        }, (0, false));
        return (b switch { 1 => Choice.KeepBoth, 2 => Choice.Skip, 3 => Choice.Replace, _ => Choice.Cancel }, all);
    }

    private bool Confirm(string title, string? more, string yes, int def = 0)
    {
        TextBlock? body = null;
        bool ok = Ask(w => { if (more != null) { body = JobWindow.Text(13, "FgDim"); body.Text = more; body.TextWrapping = TextWrapping.Wrap; } return w.Ask(title, body, new[] { "Cancel", yes }, def, 0); }, (0, false)).Item1 == 1;
        if (!ok) _cancelled = true;
        return ok;
    }

    private void Tell(string title, string text)
    {
        if (ShellOps.Silent) return;
        Ask(w => { var t = JobWindow.Text(13, "Fg"); t.Text = text; t.TextWrapping = TextWrapping.Wrap; return w.Ask(title, t, new[] { "OK" }, 0, 0); }, (0, false));
    }

    private bool AskRetry(List<Fail> fails)
    {
        if (ShellOps.Silent) return false;
        bool again = fails.Any(f => f.Retry != null);
        return Ask(w =>
        {
            var list = new StackPanel();
            foreach (var f in fails.Take(200))
            {
                var name = JobWindow.Text(13, "Fg", FontWeights.SemiBold); name.Text = Shown(f.From); name.TextTrimming = TextTrimming.CharacterEllipsis; name.ToolTip = f.From;
                var why = JobWindow.Text(12, "FgDim"); why.Text = Why(f.Hr); why.TextWrapping = TextWrapping.Wrap; why.Margin = new Thickness(0, 0, 0, 8);
                list.Children.Add(name); list.Children.Add(why);
            }
            if (fails.Count > 200) { var rest = JobWindow.Text(12, "FgDim"); rest.Text = $"and {fails.Count - 200:N0} more"; list.Children.Add(rest); }
            var body = new ScrollViewer { MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list, Focusable = false };
            string title = fails.Count == 1 ? $"One item couldn't be {(Deleting ? "deleted" : Moving ? "moved" : "copied")}" : $"{fails.Count:N0} items couldn't be {(Deleting ? "deleted" : Moving ? "moved" : "copied")}";
            return w.Ask(title, body, again ? new[] { "Skip", "Try again" } : new[] { "OK" }, again ? 1 : 0, 0);
        }, (0, false)).Item1 == 1;
    }

    // ---------- restoring over a name that is taken again ----------

    /// Where a bin item was deleted from, out of its own record ($I... beside $R...), with the real name even where Explorer hides extensions.
    internal static string? CameFrom(string bytesFile)
    {
        try
        {
            var b = File.ReadAllBytes(Record(bytesFile));
            int from = b[0] == 2 ? 28 : 24;   // version 2 (Windows 10 on) stores the length first
            return System.Text.Encoding.Unicode.GetString(b, from, b.Length - from).Split('\0')[0];
        }
        catch { return null; }
    }
    private static string Record(string bytesFile) => Path.Combine(Path.GetDirectoryName(bytesFile)!, "$I" + Path.GetFileName(bytesFile)[2..]);

    /// The bin's own restore asks Windows' question when the old name is taken, so those are asked here and moved out by the engine; the rest go to `undelete`.
    /// Returns how many left the bin.
    internal static int Restore(List<string> keys, IntPtr owner, Func<List<string>, int> undelete)
    {
        var free = new List<string>(); var taken = new List<(string Key, string To)>(); var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in keys)
        {
            var to = Places.IsBinItem(k) ? CameFrom(k[Places.BinTag.Length..]) : null;
            if (to != null && (File.Exists(to) || Directory.Exists(to) || !claimed.Add(to))) taken.Add((k, to)); else free.Add(k);
        }
        if (taken.Count == 0) return undelete(keys);

        var job = new FileJob(1, taken.Select(t => t.To).ToList(), null, 0, owner) { _ui = Application.Current?.Dispatcher is { } d && !d.CheckAccess() ? d : null };
        job.Heading = taken.Count == 1 ? $"Restoring “{Leaf(taken[0].To)}”" : $"Restoring {taken.Count:N0} items";
        var steps = new List<Step>(); (Choice C, bool All)? same = null; var names = new Dictionary<string, Info>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < taken.Count; i++)
            {
                var (key, to) = taken[i]; string real = key[Places.BinTag.Length..], dir = Path.GetDirectoryName(to)!;
                var from = job.Look(real) is { } f ? f with { Path = key } : new Info(key, false, 0, default);
                var there = job.Look(to) ?? new Info(to, from.Dir, from.Size, from.Modified);   // (two of the same name from the bin)
                if (from.Dir && there.Dir && Directory.Exists(to) && !IsLink(real) && !IsLink(to))
                {   // the folder is there again: its contents go into it one by one, as Windows merges them
                    var inside = new List<Clash>();
                    foreach (var child in job.Children(real)) if (!job.Plan(child, to, steps, inside, names)) return 0;
                    if (!job.Settle(inside, steps, names)) return 0;
                    job._merged.Add((real, to)); continue;
                }
                bool canReplace = !from.Dir && !there.Dir && File.Exists(to);
                var (choice, all) = same is { } s && (s.C != Choice.Replace || canReplace) ? s : job.AskClash(new Clash(@from with { Path = to }, dir, there, canReplace), taken.Count - i - 1);
                if (all) same = (choice, true);
                if (choice == Choice.Cancel) { job._cancelled = true; return 0; }   // nothing has been touched yet
                if (choice == Choice.Replace && canReplace) steps.Add(new Step(key, dir, "~dd" + Guid.NewGuid().ToString("N")[..10] + ".tmp", to));
                else if (choice == Choice.KeepBoth) { var n = job.FreeName(dir, Path.GetFileName(to), from.Dir, " (", ")", 2, names); names[Join(dir, n)] = from; steps.Add(new Step(key, dir, n)); }
            }
            int back = free.Count > 0 ? undelete(free) : 0;
            if (steps.Count > 0 && !job.Engine(steps)) return back;
            if (job._fails.Count > 0 && !job._cancelled) job.AskRetry(job.Failures().Select(f => f with { Retry = null }).ToList());
            foreach (var (from, to) in job._merged) PruneEmpty(from, to);
            foreach (var (key, _) in taken)
            {
                var real = key[Places.BinTag.Length..];
                if (File.Exists(real) || Directory.Exists(real)) continue;
                back++; try { File.Delete(Record(real)); } catch { }   // moving it out leaves the bin's record behind
            }
            return back;
        }
        finally { if (job._cancelled) ShellOps.Cancelled = true; job.Ui(() => job._window?.Finish()); }
    }

    // ---------- emptying the bin ----------

    [StructLayout(LayoutKind.Sequential)] private struct BinInfo { public int Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string? root, ref BinInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBinW(IntPtr owner, string? root, uint flags);

    /// Asks in DeskDrawer's window, then empties with none of Windows' windows. false with no error = you said no.
    internal static bool EmptyBin(IntPtr owner, out string? error)
    {
        error = null;
        var job = new FileJob(3, new(), null, 0, owner) { _ui = Application.Current?.Dispatcher is { } d && !d.CheckAccess() ? d : null };
        var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        string? size = SHQueryRecycleBinW(null, ref info) >= 0 && info.Items > 0 ? $"{info.Items:N0} {(info.Items == 1 ? "item" : "items")}, {FileEntry.FormatSize(info.Bytes)}. Ctrl+Z can't bring them back." : "Ctrl+Z can't bring anything back.";
        if (!ShellOps.Silent && !job.Confirm("Empty the Recycle Bin?", size, "Empty")) { job.Note(new() { "the whole Recycle Bin" }, false, null); return false; }
        bool finished = false;
        job.Ui(async () => { await Task.Delay(600); if (!finished) job._window?.Busy("Emptying the Recycle Bin…"); });
        int hr = SHEmptyRecycleBinW(owner, null, 0x7 /* NOCONFIRMATION | NOPROGRESSUI | NOSOUND */);
        finished = true; job.Ui(() => job._window?.Finish());
        if (hr < 0 && hr != Cancelled && hr != unchecked((int)0x8000FFFF) /* already empty */) error = "Windows couldn't empty the Recycle Bin: " + ShellOps.Explain(hr);
        job.Note(new() { "the whole Recycle Bin" }, error == null, error);
        return error == null;
    }

    [DllImport("shell32.dll")] private static extern void SHGetSettings(out int state, uint mask);
    /// File Explorer's "Display delete confirmation dialog" (off unless someone turned it on).
    private static bool RecycleWantsConfirm() { SHGetSettings(out int s, 0x8000 /* SSF_NOCONFIRMRECYCLE */); return (s & 4) == 0; }
}
