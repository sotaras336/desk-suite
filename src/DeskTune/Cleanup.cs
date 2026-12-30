using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeskTune;

/// One place a category's files live. System: only an administrator may delete there. Deep: subfolders too.
public sealed record CleanRoot(string Dir, bool System = false, string Pattern = "*", bool Deep = true);

/// Ticked: ticked when the page opens (only safe, rebuildable files with no downside). DayOld: leave files newer than 24 hours.
/// Busy: a reason to leave the whole category alone right now, or null.
public sealed record CleanCategory(string Id, string Title, string What, bool Ticked, bool DayOld, CleanRoot[] Roots, Func<string?>? Busy = null);

public readonly record struct FoundFile(string Path, long Size, long Written);

public sealed class CleanScan(CleanCategory category)
{
    public CleanCategory Category { get; } = category;
    public List<FoundFile> Files { get; } = new();        // what Delete may delete: exactly these, if unchanged
    public List<FoundFile> AdminFiles { get; } = new();   // visible, but in a system folder and DeskTune has no administrator rights
    public int Recent, Closed;                            // left alone as newer than a day; folders Windows won't list without administrator rights
    public string? Busy;
}

/// "Free up disk space": finds files that are safe to delete and deletes the ones the person saw. Nothing here runs by itself and nothing can be undone,
/// so every file is checked again through its own open handle just before it goes (see DeleteOne).
public static class Cleanup
{
    public static List<CleanCategory> Categories() => Categories(Folder(Environment.SpecialFolder.LocalApplicationData), Folder(Environment.SpecialFolder.Windows),
        Folder(Environment.SpecialFolder.CommonApplicationData), Protected(), Folder(Environment.SpecialFolder.UserProfile));

    /// The same folders, worked out from the ones given (the self-test gives pretend ones). A folder that came out wrong is left out altogether.
    internal static List<CleanCategory> Categories(string local, string win, string data, string[] keep, string profile)
    {
        string wer = @"Microsoft\Windows\WER", downloads = Path.Combine(win, @"SoftwareDistribution\Download");
        return new List<CleanCategory>
        {
            new("temp", "Your temporary files", "Scraps that apps and installers leave behind. Files newer than a day are left alone.", true, true,
                [new(Path.Combine(local, "Temp"))]),
            new("wintemp", "Windows temporary files", "The same kind of scraps, left by Windows and services. Files newer than a day are left alone.", true, true,
                [new(Path.Combine(win, "Temp"), true)]),
            new("update", "Windows Update leftovers", "Downloaded update installers. Windows downloads again anything it still needs.", true, false,
                [new(downloads, true)], () => UpdateBusy(downloads)),
            new("delivery", "Delivery Optimization cache", "Copies of updates kept to share with other PCs. Windows fills it again when needed.", true, false,
                [new(Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"), true)]),
            new("thumbs", "Thumbnail cache", "Small previews of your pictures and videos. Folders show previews slowly once while they are made again.", false, false,
                [new(Path.Combine(local, @"Microsoft\Windows\Explorer"), false, "thumbcache_*.db", false)]),
            new("reports", "Error reports", "Records of past crashes and errors. They help find the cause of a problem, so keep them if something is misbehaving.", false, false,
                [new(Path.Combine(local, wer, "ReportArchive")), new(Path.Combine(local, wer, "ReportQueue")),
                 new(Path.Combine(data, wer, "ReportArchive"), true), new(Path.Combine(data, wer, "ReportQueue"), true)]),
            new("dumps", "Crash dumps", "Snapshots of memory taken when an app or Windows crashed. They help find the cause, so keep them if something is misbehaving.", false, false,
                [new(Path.Combine(local, "CrashDumps"), false, "*.dmp"), new(Path.Combine(win, "Minidump"), true, "*.dmp"),
                 new(win, true, "MEMORY.DMP", false), new(Path.Combine(win, "LiveKernelReports"), true, "*.dmp")]),
        }.Select(c => c with { Roots = c.Roots.Where(r => Usable(r.Dir, keep, profile)).ToArray() }).ToList();
    }

    /// A folder that may be cleaned: a full path below a drive (not empty, relative or a whole drive), and not the person's profile or one of their
    /// own folders, nor inside one of their own, nor above either. Windows gives these paths; this holds even if one is set wrong.
    internal static bool Usable(string dir, string[] keep, string profile) =>
        Path.IsPathFullyQualified(dir) && Path.GetDirectoryName(dir) != null && Path.GetFullPath(dir) == dir && !IsProtected(dir, keep)
        && !string.Equals(dir, profile, StringComparison.OrdinalIgnoreCase) && !keep.Append(profile).Any(k => Under(k, dir));

    /// What "Include system folders" starts the administrator copy with: that page again, with the boxes you ticked or unticked as you left them.
    internal static string RestartArgs(IReadOnlyDictionary<string, bool> ticks) =>
        "--cleanup" + (ticks.Count > 0 ? " --ticks " + string.Join(",", ticks.Select(t => $"{t.Key}={(t.Value ? 1 : 0)}")) : "");

    internal static Dictionary<string, bool> ReadTicks(string[] args)
    {
        var ticks = new Dictionary<string, bool>(); int at = Array.IndexOf(args, "--ticks");
        if (at >= 0 && at + 1 < args.Length)
            foreach (var t in args[at + 1].Split(',')) if (t.Split('=') is [var id, var on] && on is "0" or "1") ticks[id] = on == "1";
        return ticks;
    }

    private static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    /// The person's own folders. Nothing in them is ever listed or deleted, whatever a category's folder says.
    public static string[] Protected()
    {
        var list = new List<string>();
        foreach (var f in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic }) list.Add(Folder(f));
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var downloads) == 0) list.Add(downloads);
        foreach (var v in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }) list.Add(Environment.GetEnvironmentVariable(v) ?? "");
        string me = Folder(Environment.SpecialFolder.UserProfile);
        foreach (var n in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music", "OneDrive" }) list.Add(Path.Combine(me, n));
        try { list.AddRange(Directory.GetDirectories(me, "OneDrive*")); } catch { }
        return list.Where(p => p.Length > 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool Under(string path, string dir) => path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + "\\", StringComparison.OrdinalIgnoreCase);
    private static bool IsProtected(string path, string[] keep) => keep.Any(k => Under(path, k) || string.Equals(path, k, StringComparison.OrdinalIgnoreCase));

    /// A file belongs to a root only by its full, plain path: no "..", inside the folder, matching its pattern, and not in one of the person's own folders.
    internal static bool Allowed(string path, CleanRoot r, string[] keep) =>
        Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path && Under(path, r.Dir) && (r.Deep || string.Equals(Path.GetDirectoryName(path), r.Dir, StringComparison.OrdinalIgnoreCase))
        && FileSystemName.MatchesSimpleExpression(r.Pattern, Path.GetFileName(path)) && !IsProtected(path, keep);

    /// False when the folder, or any folder above it, is a junction or a link: what is "inside" it may really be somewhere else.
    private static bool Plain(string dir)
    {
        for (string? d = dir; d != null && Path.GetDirectoryName(d) != null; d = Path.GetDirectoryName(d))
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    public static CleanScan Scan(CleanCategory c, bool admin, string[] keep, CancellationToken stop = default)
    {
        var s = new CleanScan(c); var recent = DateTime.UtcNow.AddHours(-24);
        foreach (var root in c.Roots)
        {
            try { if (!Plain(root.Dir)) continue; }
            catch (UnauthorizedAccessException) { s.Closed++; continue; }
            catch (IOException) { continue; }   // not there
            var into = root.System && !admin ? s.AdminFiles : s.Files;
            var folders = new Stack<string>(); folders.Push(root.Dir);
            while (folders.TryPop(out var dir))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        stop.ThrowIfCancellationRequested();
                        if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // never followed, never deleted
                        if (e is DirectoryInfo) { if (root.Deep && !IsProtected(e.FullName, keep)) folders.Push(e.FullName); continue; }
                        if (e is not FileInfo f || !Allowed(f.FullName, root, keep)) continue;
                        if (c.DayOld && (f.LastWriteTimeUtc > recent || f.CreationTimeUtc > recent)) { s.Recent++; continue; }
                        into.Add(new FoundFile(f.FullName, f.Length, f.LastWriteTimeUtc.ToFileTimeUtc()));
                    }
                }
                catch (UnauthorizedAccessException) { if (dir == root.Dir) s.Closed++; }
                catch (IOException) { }   // gone meanwhile
            }
        }
        s.Busy = s.Files.Count + s.AdminFiles.Count + s.Closed > 0 ? c.Busy?.Invoke() : null;
        return s;
    }

    /// Deletes the scanned files, and only those: each must still belong to one of the category's folders and be unchanged.
    public static (int Deleted, int Skipped, long Freed, List<string> Busy) Delete(IEnumerable<CleanScan> chosen, bool admin, string[] keep)
    {
        int deleted = 0, skipped = 0; long freed = 0; var busy = new List<string>();
        foreach (var s in chosen)
        {
            if (s.Category.Busy?.Invoke() is { } why) { busy.Add($"{s.Category.Title} left alone: {why}"); continue; }
            var roots = s.Category.Roots.Where(r => admin || !r.System).ToArray();
            foreach (var f in s.Files)
                if (roots.Any(r => Allowed(f.Path, r, keep)) && DeleteOne(f, out bool lastName)) { deleted++; if (lastName) freed += f.Size; } else skipped++;
        }
        return (deleted, skipped, freed, busy);
    }

    /// Opens the file sharing nothing (one in use can't be opened, so it is skipped), then asks Windows where that open file really is. A folder
    /// swapped for a junction since the scan gives a different real path, and nothing is deleted. The delete goes through the same handle.
    /// lastName: false when the file has another name elsewhere (a hard link), so removing this one frees nothing.
    internal static bool DeleteOne(FoundFile f, out bool lastName)
    {
        lastName = false;
        const uint DELETE = 0x10000, READ_WRITE_ATTRIBUTES = 0x180, OPEN_EXISTING = 3, OPEN_REPARSE_POINT = 0x00200000;
        string full = @"\\?\" + f.Path;
        using var h = CreateFileW(full, DELETE | READ_WRITE_ATTRIBUTES, 0, IntPtr.Zero, OPEN_EXISTING, OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h.IsInvalid) return false;
        var real = new StringBuilder(f.Path.Length + 600);
        uint n = GetFinalPathNameByHandleW(h, real, (uint)real.Capacity, 0);
        if (n == 0 || n >= real.Capacity || !string.Equals(real.ToString(), full, StringComparison.OrdinalIgnoreCase)) return false;
        if (!GetFileInformationByHandle(h, out var info) || (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        if (((long)info.SizeHigh << 32 | info.SizeLow) != f.Size || ((long)info.WrittenHigh << 32 | info.WrittenLow) != f.Written) return false;
        lastName = info.Links <= 1;
        uint flags = 0x1 /*DELETE*/ | 0x10 /*IGNORE_READONLY_ATTRIBUTE*/;
        return SetFileInformationByHandle(h, 21 /*FileDispositionInfoEx*/, ref flags, 4);
    }

    /// Windows Update's downloads must stay while it is downloading, installing or waiting for a restart. Any sign of that leaves them alone.
    private static string? UpdateBusy(string downloads)
    {
        using (var k = Op.Base(RegistryHive.LocalMachine).OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        using (var b = Op.Base(RegistryHive.LocalMachine).OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
            if (k != null || b != null) return "an update is waiting for a restart.";
        const string installing = "Windows is installing an update. Try again when it has finished.";
        if (Process.GetProcessesByName("TiWorker").Length > 0) return installing;
        try { dynamic i = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Installer")!)!; if ((bool)i.IsBusy) return installing; } catch { }
        // no "is downloading" question to ask, so: anything written there in the last hour
        try
        {
            var since = DateTime.UtcNow.AddHours(-1);
            if (new DirectoryInfo(downloads).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Any(f => f.LastWriteTimeUtc > since))
                return "an update was downloading in the last hour.";
        }
        catch { }
        return null;
    }

    public static string SizeText(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):N1} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):N0} MB" : b >= 1024 ? $"{b / 1024.0:N0} KB" : $"{b:N0} bytes";

    /// Part of --selftest. Every file it deletes it made itself, in its own folder beside the report (not in Temp: a packaged launcher redirects that).
    public static IEnumerable<(string, bool, string)> Checks(string beside)
    {
        var results = new List<(string, bool, string)>();
        void Check(string name, bool ok, string extra = "") => results.Add(("cleanup: " + name, ok, extra));
        string t = Path.Combine(beside, "desktune-cleanup-test-" + Guid.NewGuid().ToString("N")[..8]), rootDir = Path.Combine(t, "root"), outside = Path.Combine(t, "outside");
        var old = DateTime.UtcNow.AddDays(-3);
        string Make(string path, string text = "12345", bool aged = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text);
            if (aged) { File.SetCreationTimeUtc(path, old); File.SetLastWriteTimeUtc(path, old); }
            return path;
        }
        bool Junction(string link, string to) => Op.Run("cmd.exe", $"/c mklink /J \"{link}\" \"{to}\"") == 0;
        void Unlink(string link) { try { if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link); } catch { } }
        try
        {
            string[] keep = { Path.Combine(rootDir, "Documents") };
            var cat = new CleanCategory("t", "Test", "", true, true, [new(rootDir)]);
            string plain = Make(Path.Combine(rootDir, "a.tmp")), deep = Make(Path.Combine(rootDir, "sub", "b.tmp")), ro = Make(Path.Combine(rootDir, "ro.tmp"));
            File.SetAttributes(ro, FileAttributes.ReadOnly);
            string fresh = Make(Path.Combine(rootDir, "new.tmp"), aged: false), mine = Make(Path.Combine(rootDir, "Documents", "letter.txt"));
            string changed = Make(Path.Combine(rootDir, "changed.tmp")), open = Make(Path.Combine(rootDir, "open.tmp"));
            string swapped = Make(Path.Combine(rootDir, "swap", "c.tmp")), twin = Make(Path.Combine(outside, "swap", "c.tmp")), far = Make(Path.Combine(outside, "far.tmp"));
            bool linked = Junction(Path.Combine(rootDir, "link"), outside);

            var s = Scan(cat, false, keep);
            var names = s.Files.Select(f => Path.GetRelativePath(rootDir, f.Path)).OrderBy(x => x).ToArray();
            Check("lists old files, leaves new ones, never enters a junction or one of your own folders",
                linked && names.SequenceEqual(new[] { "a.tmp", "changed.tmp", "open.tmp", "ro.tmp", @"sub\b.tmp", @"swap\c.tmp" }) && s.Recent == 1, $"junction made {linked}, {string.Join(", ", names)}, recent {s.Recent}");

            // after the scan: one file changes, one appears, one is opened, a folder is swapped for a junction, and two paths are forged into the list
            File.AppendAllText(changed, "more");
            string later = Make(Path.Combine(rootDir, "later.tmp"));
            Directory.Delete(Path.Combine(rootDir, "swap"), true); bool swap = Junction(Path.Combine(rootDir, "swap"), Path.Combine(outside, "swap"));
            static FoundFile Of(string p) { var i = new FileInfo(p); return new(p, i.Length, i.LastWriteTimeUtc.ToFileTimeUtc()); }
            var forged = new[] { Of(far), Of(far) with { Path = rootDir + @"\..\outside\far.tmp" }, Of(mine) };
            s.Files.AddRange(forged);
            (int Deleted, int Skipped, long Freed, List<string> Busy) got;
            using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) got = Delete([s], false, keep);
            Check("deletes what was scanned, read-only too, and says how much", !File.Exists(plain) && !File.Exists(deep) && !File.Exists(ro) && got.Deleted == 3 && got.Freed == 15, $"deleted {got.Deleted}, freed {got.Freed}");
            Check("skips a file that changed, one in use, and leaves one that wasn't in the scan", File.Exists(changed) && File.Exists(open) && File.Exists(later) && File.Exists(fresh));
            Check("a parent folder swapped for a junction at delete time deletes nothing through it", swap && File.Exists(twin), $"swapped {swap}");
            Check("refuses a path outside the folder, one with .. in it, and one in your own folders", File.Exists(far) && File.Exists(mine) && got.Skipped == 6, $"skipped {got.Skipped}");
            Check("the handle check refuses a path that goes through a junction", !DeleteOne(Of(Path.Combine(rootDir, "link", "far.tmp")), out _) && File.Exists(far));

            var through = Scan(cat with { Roots = [new(Path.Combine(rootDir, "link"))] }, false, keep);
            Check("a category folder that is itself a junction is not read", through.Files.Count == 0);

            string kept = Make(Path.Combine(outside, "kept.doc")), linkRoot = Path.Combine(t, "links"), one = Make(Path.Combine(linkRoot, "one.tmp"));
            bool hard = CreateHardLinkW(Path.Combine(linkRoot, "elsewhere.tmp"), kept, IntPtr.Zero) && CreateHardLinkW(Path.Combine(linkRoot, "two.tmp"), one, IntPtr.Zero);
            var names2 = Delete([Scan(cat with { Roots = [new(linkRoot)] }, false, keep)], false, keep);
            Check("a second name of one file frees nothing: only its last name counts", hard && names2.Deleted == 3 && names2.Freed == 5 && File.ReadAllText(kept) == "12345", $"deleted {names2.Deleted}, freed {names2.Freed}");

            var system = cat with { Roots = [new(outside, true)] };
            var sys = Scan(system, false, keep); sys.Files.AddRange(sys.AdminFiles);
            var none = Delete([sys], false, keep);
            Check("system folders: listed but never deleted without administrator rights", sys.AdminFiles.Count > 0 && none.Deleted == 0 && File.Exists(far), $"{sys.AdminFiles.Count} listed, {none.Deleted} deleted");
            var waiting = Scan(cat with { Busy = () => "busy" }, false, keep);
            var held = Delete([waiting], false, keep);
            Check("a category that is busy (an update under way) is left alone", waiting.Busy == "busy" && waiting.Files.Count > 0 && held.Deleted == 0 && held.Busy.Count == 1 && File.Exists(later));

            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            bool stopped = false; try { Scan(cat, false, keep, cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
            Check("a scan can be stopped", stopped);
        }
        catch (Exception ex) { Check("no exception", false, ex.ToString()); }
        finally
        {
            Unlink(Path.Combine(rootDir, "link")); Unlink(Path.Combine(rootDir, "swap"));   // the links first: deleting the test folder must not go through them
            try { foreach (var f in Directory.EnumerateFiles(t, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(t, true); } catch { }
        }

        var real = Categories(); var mineToo = Protected();
        var bad = real.SelectMany(c => c.Roots).Where(r => mineToo.Any(k => Under(r.Dir, k) || string.Equals(r.Dir, k, StringComparison.OrdinalIgnoreCase) || Under(k, r.Dir))).Select(r => r.Dir).ToList();
        int folders = real.Sum(c => c.Roots.Length);
        Check("no real folder is, holds or sits in Desktop, Documents, Downloads, Pictures, Videos, Music or OneDrive, and none was dropped as wrong", bad.Count == 0 && mineToo.Length >= 6 && folders == 13, $"{folders} folders {string.Join("; ", bad)}");

        // Windows gives a wrong folder (all pretend paths, nothing is read): a whole drive, the profile, a personal folder or one above it, empty, relative
        const string me = @"C:\Users\someone"; string[] theirs = { me + @"\Documents", me + @"\Desktop", me + @"\OneDrive", @"D:\Data\Pictures" };
        var wrong = new[] { "", "Temp", @"..\Temp", @"C:Temp", @"C:\", @"D:\", @"C:\Users", me, me.ToUpperInvariant(), theirs[0], theirs[1], theirs[2] + @"\work\Temp", theirs[0].ToLowerInvariant() + @"\Temp", @"D:\Data", me + @"\AppData\..\Documents" }
            .Where(d => Usable(d, theirs, me)).ToList();
        Check("a drive, the profile, a personal folder, one inside or above it, an empty or relative path is never cleaned", wrong.Count == 0, string.Join("; ", wrong));
        var moved = Categories(me + @"\Documents", "", "", theirs, me).Sum(c => c.Roots.Length);
        Check("folders built on a personal folder or on nothing are left out", moved == 0, $"{moved} kept");

        var ticksOut = new Dictionary<string, bool> { ["temp"] = false, ["dumps"] = true };
        string passed = RestartArgs(ticksOut); var back = ReadTicks(passed.Split(' '));
        Check("your ticks go with you through the administrator restart", passed == "--cleanup --ticks temp=0,dumps=1" && back.Count == 2 && !back["temp"] && back["dumps"], passed);
        Check("no ticks, or nonsense, changes no box", RestartArgs(new Dictionary<string, bool>()) == "--cleanup" && ReadTicks(["--cleanup"]).Count == 0 && ReadTicks(["--ticks"]).Count == 0 && ReadTicks(["--ticks", "temp,dumps=yes,=,"]).Count == 0);
        var ticked = string.Join(",", real.Where(c => c.Ticked).Select(c => c.Id));
        Check("only files with no downside start ticked", ticked == "temp,wintemp,update,delivery", ticked);
        return results;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint Attributes, CreatedLow, CreatedHigh, ReadLow, ReadHigh, WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFileInformationByHandle(SafeFileHandle h, int cls, ref uint info, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool CreateHardLinkW(string name, string existing, IntPtr security);   // for Checks
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}
