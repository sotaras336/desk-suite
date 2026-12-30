using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using static Microsoft.Win32.RegistryHive;

namespace DeskTune;

/// Other apps' services that start with Windows, and their sign-in, start-up and updater tasks. Anything Windows, a driver,
/// security software or the Desk apps need is left out, as is anything whose program can't be told. None of them is in a preset.
public static partial class Catalogue
{
    public const string StarterCategory = "Hidden background starters";

    private sealed record Starter(string Name, string Maker, string Exe, bool Task, List<Op> Ops);

    static IEnumerable<Tweak> Starters()
    {
        var security = SecurityProducts();
        var found = new Dictionary<string, Starter>(StringComparer.OrdinalIgnoreCase);
        void Add(string id, string name, string maker, string exe, bool task, Op op)
        {
            if (!found.TryGetValue(id, out var s)) found[id] = s = new(name, maker, exe, task, new());
            s.Ops.Add(op);   // two installed versions of one updater are one switch
        }

        using (var root = Op.Base(LocalMachine).OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
            foreach (var name in root?.GetSubKeyNames() ?? Array.Empty<string>())
                try
                {
                    using var k = root!.OpenSubKey(name);
                    if (k?.GetValue("Type") is not int type || (type & 0x30) == 0 || (type & 0xC0) != 0) continue;   // programs only: no drivers, no per-user templates
                    if (k.GetValue("LaunchProtected") is int p && p > 0) continue;   // protected by Windows: antivirus
                    string id = "service:" + Unversioned(name);
                    if (k.GetValue("Start") is not 2 && !Log.Touched(id)) continue;
                    string exe = ProgramPath(k.GetValue("ImagePath") as string ?? "");
                    var (maker, what) = About(exe);
                    string shown = k.GetValue("DisplayName") as string is { Length: > 0 } d && d[0] != '@' ? d : what.Length > 0 ? what : name;
                    if (!LeaveOut(exe, maker, name + " " + shown, security)) Add(id, Pretty(shown), maker, exe, false, new ServiceOp(name));
                }
                catch { }   // a service Windows won't let us read isn't one to offer

        try { Walk(TaskOp.Scheduler().GetFolder("\\")); } catch { }
        void Walk(dynamic folder)
        {
            if (((string)folder.Path).Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;
            foreach (dynamic t in folder.GetTasks(1))   // 1: hidden tasks too
                try
                {
                    string path = t.Path, name = t.Name, id = "task:" + Unversioned(path);
                    bool enabled = t.Enabled;
                    if (!enabled && !Log.Touched(id)) continue;
                    dynamic def = t.Definition;
                    var triggers = new List<int>(); foreach (dynamic tr in def.Triggers) triggers.Add((int)tr.Type);
                    string exe = ""; foreach (dynamic a in def.Actions) { if ((int)a.Type == 0) exe = ProgramPath("\"" + ((string)a.Path).Trim('"') + "\""); break; }
                    if (!StartsByItself(triggers, name, exe)) continue;
                    var (maker, _) = About(exe);
                    if (!LeaveOut(exe, maker, path, security)) Add(id, Pretty(name), maker, exe, true, new TaskOp(path, enabled));
                }
                catch { }
            foreach (dynamic sub in folder.GetFolders(0)) Walk(sub);
        }

        foreach (var (id, s) in found)
            yield return new Tweak
            {
                Id = id, Category = StarterCategory, Starter = true, Ops = s.Ops, Processes = new[] { Path.GetFileNameWithoutExtension(s.Exe) }, Exe = s.Exe,
                Title = $"Turn off {s.Name} ({(s.Task ? "scheduled task" : "service")})",
                Lose = WhatYouLose(s.Name, s.Maker, s.Exe),
            };
    }

    /// Triggers 8 (start-up) and 9 (sign-in) count; an updater counts on a timer too. A task with no trigger only runs when asked.
    public static bool StartsByItself(IReadOnlyCollection<int> triggers, string name, string exe) =>
        triggers.Any(t => t is 8 or 9) || triggers.Count > 0 && IsUpdater(name, exe);

    static bool IsUpdater(string name, string exe) => (name + " " + Path.GetFileName(exe)).Contains("updat", StringComparison.OrdinalIgnoreCase);

    public static string WhatYouLose(string name, string maker, string exe)
    {
        if (IsUpdater(name, exe)) return $"Its app updating itself in the background, security fixes included. It looks like an updater{(maker.Length > 0 ? " from " + maker.TrimEnd('.') : "")}.";
        if (maker.Length > 0) return $"DeskTune doesn't know what stops working without it. It is from {maker.TrimEnd('.')} ({Path.GetFileName(exe)}).";
        return $"DeskTune doesn't know what this is or what needs it. Leave it on unless you do ({exe}).";
    }

    /// The program in a service's or task's command line, with %variables% filled in. "" when it isn't a full path.
    public static string ProgramPath(string command)
    {
        string c = Environment.ExpandEnvironmentVariables(command).Trim();
        if (c.StartsWith(@"\??\")) c = c[4..];
        string exe = ExeOf(c);
        return Path.IsPathFullyQualified(exe) ? exe : "";
    }

    /// Company and description from the program file. The build kit's stand-in company name says nothing, so it counts as none.
    static (string Maker, string What) About(string exe)
    {
        try
        {
            if (exe.Length == 0 || !File.Exists(exe)) return ("", "");
            var v = FileVersionInfo.GetVersionInfo(exe); string maker = v.CompanyName?.Trim() ?? "";
            return (maker.StartsWith("Windows (R)") ? "" : maker, v.FileDescription?.Trim() ?? "");
        }
        catch { return ("", ""); }
    }

    static readonly Regex SecurityWords = new(@"\b(panda|mcafee|norton|symantec|gen digital|avast|avg|avira|kaspersky|bitdefender|eset|sophos|trend ?micro|malwarebytes|f-secure|withsecure|webroot|comodo|crowdstrike|sentinelone|sentinel labs|check ?point|fortinet|forticlient|palo alto|zscaler|cylance|carbon black|emsisoft|g data|quick ?heal|k7|totalav|bullguard|anti-?virus|anti-?malware|firewall|endpoint)\b", RegexOptions.IgnoreCase);

    public static bool LeaveOut(string exe, string maker, string name, IReadOnlyCollection<(string Folder, string Maker)> security)
    {
        if (exe.Length == 0 || !Path.IsPathFullyQualified(exe)) return true;   // can't tell what it is
        bool Under(string folder) => folder.Length > 0 && exe.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        if (Under(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) || exe.Contains(@"Drivers\", StringComparison.OrdinalIgnoreCase)) return true;   // Windows, and drivers' own helpers ("Samsung\USB Drivers")
        if (maker.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || exe.Contains(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return true;
        if (exe.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Desk"), StringComparison.OrdinalIgnoreCase)) return true;
        if (security.Any(s => Under(s.Folder) || s.Maker.Length > 0 && s.Maker.Equals(maker, StringComparison.OrdinalIgnoreCase))) return true;
        return SecurityWords.IsMatch(name + " " + maker + " " + exe.Replace('\\', ' ').Replace('_', ' '));
    }

    /// The antivirus and firewall programs Windows Security knows about.
    static List<(string Folder, string Maker)> SecurityProducts()
    {
        var list = new List<(string, string)>();
        foreach (var kind in new[] { "AntiVirusProduct", "FirewallProduct" })
            try
            {
                foreach (dynamic p in Wmi(@"root\SecurityCenter2").ExecQuery("SELECT * FROM " + kind))
                {
                    string exe = ProgramPath("\"" + (string)p.Properties_.Item("pathToSignedProductExe").Value + "\"");
                    var (maker, _) = About(exe);
                    if (exe.Length > 0 && !maker.StartsWith("Microsoft")) list.Add((Path.GetDirectoryName(exe)!, maker));
                }
            }
            catch { }   // no Security Center (Windows Server): the list of names still applies
        return list;
    }

    static dynamic Wmi(string space)
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
        return locator.ConnectServer(".", space);
    }

    /// Versions and GUIDs change at every update (GoogleUpdaterService160.0.1), and the switch must stay the same one.
    public static string Unversioned(string name)
    {
        string s = Regex.Replace(Regex.Replace(name, @"\{[0-9A-Fa-f-]{36}\}", ""), @"[ _-]?v?\d+(\.\d+)+", "").Trim();
        return s.Length == 0 || s.EndsWith('\\') ? name : s;   // nothing but a GUID or number: stripping it would merge unrelated programs into one nameless switch
    }

    static string Pretty(string name) => Unversioned(Regex.Replace(name, @"\s*\([^()]*\d+\.\d+[^()]*\)", ""));

    // ---------------------------------------------------------------- Recall and Click to Do (Copilot+ PCs only)

    static bool? _recall;
    static string RecallNote => Path.Combine(Path.GetDirectoryName(Log.File)!, "recall.txt");

    /// What the last look found, so their switches are there from the first draw.
    public static bool HasRecall => _recall ??= ReadRecallNote();
    static bool ReadRecallNote() { try { return File.ReadAllText(RecallNote) == "1"; } catch { return false; } }

    /// Only Copilot+ PCs have them: those have an NPU and list the "Recall" optional feature. Asking for that takes a couple of
    /// seconds, so PCs without an NPU aren't asked, and the answer is kept for next time.
    public static void ScanRecall()
    {
        try
        {
            bool has = false;
            using (var npu = Op.Base(LocalMachine).OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{f01a9d53-3ff6-48d2-9f97-c8a7004be10c}"))
                if (npu?.SubKeyCount > 0)
                    foreach (dynamic f in Wmi(@"root\cimv2").ExecQuery("SELECT * FROM Win32_OptionalFeature WHERE Name='Recall'"))
                        has = (int)f.Properties_.Item("InstallState").Value != 3;   // 3 = not there
            _recall = has;
            Directory.CreateDirectory(Path.GetDirectoryName(RecallNote)!); File.WriteAllText(RecallNote, has ? "1" : "0");
        }
        catch { }
    }
}
