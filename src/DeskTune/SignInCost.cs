using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DeskTune;

/// What each startup program used at sign-in. Measured numbers only, from whichever of these is newer:
///  - Windows' own StartupInfo files (the signed-in user can read theirs by name, no administrator needed): processor and disk
///    in the first 90 seconds. Windows stops writing them on some PCs.
///  - DeskTune's own look two minutes after sign-in (Watch.cs): processor time only.
public static class SignInCost
{
    public sealed record Use(double Cpu, long? Disk);
    public sealed record Measured(DateTime When, bool ByWindows, Dictionary<string, Use> Apps);   // by program name, no ".exe"

    static string Own => Path.Combine(Path.GetDirectoryName(Log.File)!, "signin-cost.json");
    static Dictionary<string, Use> Empty() => new(StringComparer.OrdinalIgnoreCase);

    public static Measured? Latest(IEnumerable<Tweak>? all = null)
    {
        using var me = WindowsIdentity.GetCurrent();
        return Pick(FromWindows(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"wdi\LogFiles\StartupInfo"), me.User!.Value, Starts(all)), FromDeskTune());
    }

    /// DeskTune's own look wins only for a later sign-in: for the same one, Windows' numbers are fuller (disk too, from the first second).
    public static Measured? Pick(Measured? windows, Measured? own) =>
        windows == null || own != null && own.When - windows.When > TimeSpan.FromMinutes(10) ? own : windows;

    /// What a startup switch is looked up by: its program names, or a Store app's package.
    static IEnumerable<string> Keys(Tweak t) => t.Id.StartsWith("appstartup:") ? new[] { t.Id.Split(':')[1] } : t.Processes;
    static HashSet<string> Starts(IEnumerable<Tweak>? all) => new((all ?? Array.Empty<Tweak>()).Where(NewStartup.Starts).SelectMany(Keys), StringComparer.OrdinalIgnoreCase);

    /// The newest of the five files. Listing the folder is refused, opening each by name isn't.
    public static Measured? FromWindows(string dir, string sid, ISet<string>? starts = null)
    {
        foreach (var f in Enumerable.Range(1, 5).Select(i => new FileInfo(Path.Combine(dir, $"{sid}_StartupInfo{i}.xml")))
                     .Where(f => f.Exists).OrderByDescending(f => f.LastWriteTime))
            try { return Parse(System.IO.File.ReadAllText(f.FullName), f.LastWriteTime, starts); }
            catch { }   // half written or not what we expect: the one before
        return null;
    }

    /// Processes of one program are added up. A value in a unit we don't know is left out, never converted by guess.
    public static Measured Parse(string xml, DateTime when, ISet<string>? starts = null)
    {
        var root = XDocument.Parse(xml).Root!;
        if (root.Name != "StartupData") throw new FormatException("not a StartupInfo file");
        var procs = new List<Proc>();
        static long? Value(XElement p, string tag, string unit) =>
            p.Element(tag) is { } e && (string?)e.Attribute("Units") == unit && long.TryParse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        foreach (var p in root.Elements("Process"))
        {
            string path = (string?)p.Attribute("Name") ?? "", name = Path.GetFileNameWithoutExtension(path);
            if (name.Length == 0 || Value(p, "CpuUsage", "us") is not { } us) continue;
            procs.Add(new((int?)p.Attribute("PID") ?? 0, (int?)p.Element("ParentPID") ?? 0, (double?)p.Attribute("StartedInTraceSec") ?? 0, name, path, us / 1e6, Value(p, "DiskUsage", "bytes")));
        }
        return new(when, true, Total(procs, starts ?? new HashSet<string>()));
    }

    /// One process that ran at sign-in.
    public sealed record Proc(int Id, int Parent, double Start, string Name, string Path, double Cpu, long? Disk);

    /// Adds the processes up per program. An app's helper (its web view, or a program from its own folder) counts as the startup program
    /// that started it. "starts" holds the startup programs' names and, for Store apps, their packages.
    public static Dictionary<string, Use> Total(IReadOnlyList<Proc> procs, ISet<string> starts)
    {
        var apps = Empty();
        var byId = procs.ToLookup(p => p.Id);
        string? Named(Proc p) => Package(p.Path) is { Length: > 0 } k && starts.Contains(k) ? k : starts.Contains(p.Name) ? p.Name : null;
        foreach (var p in procs)
        {
            var o = p;   // up to the nearest startup program; a parent started before its child (a process number is reused)
            for (int i = 0; i < 16 && Named(o) == null && byId[o.Parent].Where(x => x != o && x.Start <= o.Start).MaxBy(x => x.Start) is { } up; i++) o = up;
            string key = Named(p) ?? (Named(o) is { } owner && Helper(p, o) ? owner : p.Name);
            apps[key] = apps.TryGetValue(key, out var had) ? new(had.Cpu + p.Cpu, had.Disk is { } a && p.Disk is { } b ? a + b : null) : new(p.Cpu, p.Disk);
        }
        return apps;
    }

    /// Not every child: a browser opened from a startup app isn't that app's cost.
    static bool Helper(Proc child, Proc owner) =>
        child.Name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase)
        || Path.GetDirectoryName(owner.Path) is { Length: > 3 } dir && child.Path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);

    /// "...\WindowsApps\MSTeams_26151.1.0_x64__8wekyb3d8bbwe\ms-teams.exe" -> "MSTeams_8wekyb3d8bbwe"; "" for anything else.
    static string Package(string path) =>
        Regex.Match(path, @"\\WindowsApps\\([^\\_]+)_[^\\]*_([^\\_]+)\\", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value + "_" + m.Groups[2].Value : "";

    /// Called two minutes after sign-in. A look long after it (run by hand, or one that had to wait) records nothing: what
    /// started since then wasn't started by signing in.
    public static void Record(IEnumerable<Tweak> all) => Record(all, SignedIn(), DateTime.Now);

    public static void Record(IEnumerable<Tweak> all, DateTime signedIn, DateTime now)
    {
        if (now - signedIn > TimeSpan.FromMinutes(10)) return;
        try
        {
            var starts = Starts(all);
            var procs = new List<Proc>();
            int session; using (var me = Process.GetCurrentProcess()) session = me.SessionId;
            foreach (var p in Process.GetProcesses())
                using (p)
                    try
                    {
                        if (p.SessionId != session || p.StartTime < signedIn.AddMinutes(-1)) continue;
                        var (parent, path) = From(p.Id);
                        procs.Add(new(p.Id, parent, (p.StartTime - signedIn).TotalSeconds, p.ProcessName, path, p.TotalProcessorTime.TotalSeconds, null));
                    }
                    catch { }   // not ours to look into, or gone: no data
            var apps = Empty();
            foreach (var (name, use) in Total(procs, starts)) if (starts.Contains(name)) apps[name] = use;
            if (apps.Count == 0) return;
            Directory.CreateDirectory(Path.GetDirectoryName(Own)!);
            System.IO.File.WriteAllText(Own, JsonSerializer.Serialize(new Measured(now, false, apps)));
        }
        catch { }   // a measurement that fails must not take the sign-in note with it
    }

    /// A running program's parent and file: 0 and "" where Windows won't say. (WMI would answer too, but takes seconds, at sign-in.)
    static (int Parent, string Path) From(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == IntPtr.Zero) return (0, "");
        try
        {
            var b = new BasicInfo();
            int parent = NtQueryInformationProcess(h, 0, ref b, Marshal.SizeOf<BasicInfo>(), out _) == 0 ? (int)b.Parent : 0;
            var path = new StringBuilder(1024); int n = path.Capacity;
            return (parent, QueryFullProcessImageNameW(h, 0, path, ref n) ? path.ToString() : "");
        }
        finally { CloseHandle(h); }
    }
    [StructLayout(LayoutKind.Sequential)] struct BasicInfo { public IntPtr ExitStatus, Peb, Affinity, Priority, Id, Parent; }
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr p, int flags, StringBuilder path, ref int size);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr p, int what, ref BasicInfo info, int size, out int got);

    /// When this Windows session signed in. Not answered: five minutes ago.
    static DateTime SignedIn()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1 /*this session*/, 24 /*WTSSessionInfo*/, out var info, out int size)) return DateTime.Now.AddMinutes(-5);
        try { long t = size >= 208 ? Marshal.ReadInt64(info, 200) /*WTSINFOW.LogonTime*/ : 0; return t > 0 ? DateTime.FromFileTime(t) : DateTime.Now.AddMinutes(-5); }
        finally { WTSFreeMemory(info); }
    }
    [DllImport("wtsapi32.dll")] static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr info, out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr info);

    static Measured? FromDeskTune()
    {
        try
        {
            var m = JsonSerializer.Deserialize<Measured>(System.IO.File.ReadAllText(Own))!;
            return m with { Apps = new(m.Apps, StringComparer.OrdinalIgnoreCase) };
        }
        catch { return null; }
    }

    static bool Old(Measured m) => DateTime.Now - m.When > TimeSpan.FromDays(7);

    /// The line under a startup switch. Old numbers carry their date: the note about it is far from most rows, and the background starters sit above it.
    public static string Line(Measured? m, Tweak t)
    {
        var used = m == null ? new() : Keys(t).Where(m.Apps.ContainsKey).Select(p => m.Apps[p]).ToList();
        if (used.Count == 0) return "At sign-in: no data.";
        string on = Old(m!) ? $" on {m!.When:d MMM yyyy}" : "";
        string disk = used.All(u => u.Disk != null) ? $" and {used.Sum(u => u.Disk!.Value) / 1048576.0:N1} MB of disk" : "";
        return $"At sign-in{on}: {used.Sum(u => u.Cpu):N1} s of processor time{disk}.";
    }

    /// Says where the numbers come from and how old they are, above the list.
    public static string About(Measured? m) =>
        m == null ? "Nothing has been measured at sign-in yet. Turn on \"Tell me at sign-in\" in Settings and DeskTune measures the next one."
        : m.ByWindows ? $"Sign-in numbers: measured by Windows on {m.When:d MMM yyyy}, first 90 seconds."
            + (Old(m) ? " Windows has not measured a newer sign-in. With \"Tell me at sign-in\" on, DeskTune measures the next one." : "")
        : $"Sign-in numbers: measured by DeskTune on {m.When:d MMM yyyy}, processor time in the first two minutes or so.";
}
