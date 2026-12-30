using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DeskTune;

/// One small, exactly reversible change. Apply() returns what was there before (as JSON, so it survives a restart in the undo log);
/// Restore() puts it back. IsApplied tells whether the change is in effect right now (whoever made it).
public abstract class Op
{
    public bool Admin { get; init; }
    public abstract bool IsApplied { get; }
    /// What Apply is about to replace, read without changing anything: the undo log writes it down first.
    public abstract JsonNode Read();
    public abstract JsonNode Apply();
    public abstract void Restore(JsonNode before);
    public abstract string Describe();

    public static RegistryKey Base(RegistryHive h) => RegistryKey.OpenBaseKey(h, RegistryView.Registry64);

    /// Runs a console tool hidden and waits (sc.exe, powershell). Returns its exit code.
    public static int Run(string exe, string args, int timeoutMs = 60000)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return -1; }   // the whole tree: powershell's own children too
        return p.ExitCode;
    }
}

/// A registry value set to a fixed value (DWORD or binary). Undo writes the old value back, or deletes it if there was none.
public sealed class RegOp : Op
{
    public RegistryHive Hive { get; }
    public string Key { get; }
    public string Name { get; }
    public object Value { get; }
    public RegistryValueKind Kind { get; }

    public RegOp(RegistryHive hive, string key, string name, object value, RegistryValueKind kind = RegistryValueKind.DWord)
    { Hive = hive; Key = key; Name = name; Value = value; Kind = kind; Admin = hive == RegistryHive.LocalMachine || IsPolicy(key); }

    /// Policy keys are read-only without administrator rights, in the user's own part of the registry too.
    static bool IsPolicy(string key) => key.StartsWith(@"Software\Policies\", StringComparison.OrdinalIgnoreCase) || key.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\Policies\", StringComparison.OrdinalIgnoreCase);

    public object? Current { get { using var k = Base(Hive).OpenSubKey(Key); return k?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames); } }

    /// Windows' own setting can have the thing off already while this value is missing. A value that is there wins.
    public Func<bool>? OffAnyway { get; init; }
    public override bool IsApplied => Current is { } c ? (c is byte[] a && Value is byte[] b ? a.AsSpan().SequenceEqual(b) : Convert.ToString(c) == Convert.ToString(Value)) : OffAnyway?.Invoke() == true;

    public override JsonNode Read() { using var k = Base(Hive).OpenSubKey(Key); return k == null ? new JsonObject { ["exists"] = false } : Snapshot(k, Name); }

    public override JsonNode Apply()
    {
        var before = Read();
        using var k = Base(Hive).CreateSubKey(Key, true);
        k.SetValue(Name, Value, Kind);
        return before;
    }

    public override void Restore(JsonNode before)
    {
        using var k = Base(Hive).CreateSubKey(Key, true);
        Put(k, Name, before);
    }

    /// {"exists":false} or {"exists":true,"kind":"DWord","value":...}: enough to recreate the value exactly.
    public static JsonNode Snapshot(RegistryKey k, string name)
    {
        var v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (v == null) return new JsonObject { ["exists"] = false };
        var kind = k.GetValueKind(name);
        JsonNode val = v switch { byte[] b => Convert.ToBase64String(b), string[] m => new JsonArray(m.Select(x => (JsonNode?)x).ToArray()), int i => i, long l => l, _ => v.ToString()! };
        return new JsonObject { ["exists"] = true, ["kind"] = kind.ToString(), ["value"] = val };
    }

    public static void Put(RegistryKey k, string name, JsonNode before)
    {
        if (!(bool)before["exists"]!) { k.DeleteValue(name, false); return; }
        var kind = Enum.Parse<RegistryValueKind>((string)before["kind"]!);
        var node = before["value"]!;
        object v = kind switch
        {
            RegistryValueKind.Binary => Convert.FromBase64String((string)node!),
            RegistryValueKind.DWord => (int)node,
            RegistryValueKind.QWord => (long)node,
            RegistryValueKind.MultiString => node.AsArray().Select(x => (string)x!).ToArray(),
            _ => (string)node!,
        };
        k.SetValue(name, v, kind);
    }

    public override string Describe() => $"{(Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}\\{Key}\\{Name} = {(Value is byte[] b ? Convert.ToHexString(b) : Value)}";
}

/// A Windows service set to Disabled and stopped. Undo restores its start type (including "Automatic (delayed start)"), and starts it again if it was automatic.
public sealed class ServiceOp : Op
{
    public string Name { get; }
    private string Key => $@"SYSTEM\CurrentControlSet\Services\{Name}";

    public ServiceOp(string name) { Name = name; Admin = true; }

    public bool Exists { get { using var k = Base(RegistryHive.LocalMachine).OpenSubKey(Key); return k?.GetValue("Start") != null; } }
    private int Start { get { using var k = Base(RegistryHive.LocalMachine).OpenSubKey(Key); return k?.GetValue("Start") is int s ? s : -1; } }
    private int Delayed { get { using var k = Base(RegistryHive.LocalMachine).OpenSubKey(Key); return k?.GetValue("DelayedAutostart") is int d ? d : 0; } }

    public override bool IsApplied => Start == 4;

    public override JsonNode Read() => new JsonObject { ["start"] = Start, ["delayed"] = Delayed };

    public override JsonNode Apply()
    {
        var before = Read();
        if (Run("sc.exe", $"config \"{Name}\" start= disabled", 15000) != 0) throw new InvalidOperationException($"Windows refused to change the service {Name}.");
        Run("sc.exe", $"stop \"{Name}\"", 20000);
        return before;
    }

    /// Undo used to ignore what sc.exe answered: without administrator rights, or when Windows refused, nothing changed but the change was still marked as undone,
    /// and the switch could never be put back from DeskTune again. Now it checks, and throws when the service didn't really get its start type back (the undo
    /// log then keeps the change, so it can be tried again). Older undo logs have no "delayed": those services come back as plain Automatic, as before.
    public override void Restore(JsonNode before)
    {
        int s = (int)before["start"]!;
        bool delayed = s == 2 && before["delayed"] is JsonNode d && (int)d == 1;
        if (!Exists) return;   // the service is gone (removed by Windows or its app): nothing left to put back
        if (!Elevation.IsAdmin) throw new InvalidOperationException($"service {Name} needs administrator rights to put back");
        string type = s switch { 2 => delayed ? "delayed-auto" : "auto", 3 => "demand", 4 => "disabled", 0 => "boot", 1 => "system", _ => "demand" };
        int code = Run("sc.exe", $"config \"{Name}\" start= {type}", 15000);   // a stuck service must not hold "Applying" for a minute per switch
        int want = s is >= 0 and <= 4 ? s : 3;
        if (code != 0 || Start != want) throw new InvalidOperationException($"Windows refused to put back the service {Name} (sc.exe answered {code})");
        if (s == 2) Run("sc.exe", $"start \"{Name}\"", 20000);   // not checked: its start type is back, and Windows starts it at the next restart anyway
    }

    public override string Describe() => $"service {Name} -> disabled";
}

/// A scheduled task, disabled the way Task Scheduler's own Disable does it: the task itself stays.
public sealed class TaskOp : Op
{
    public string TaskPath { get; }
    private bool? _enabled;   // what the scan saw, so drawing the list doesn't ask the scheduler again and again

    public TaskOp(string path, bool? enabled = null) { TaskPath = path; _enabled = enabled; Admin = true; }

    public static dynamic Scheduler()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        s.Connect(); return s;
    }

    /// null when there is no such task. Any other trouble (no rights) is thrown, so it isn't mistaken for "gone".
    private dynamic? Find()
    {
        try { return Scheduler().GetFolder("\\").GetTask(TaskPath); }
        catch (System.IO.FileNotFoundException) { return null; }
        catch (System.IO.DirectoryNotFoundException) { return null; }
    }

    private bool? Enabled { get { try { dynamic? t = Find(); return t == null ? null : (bool)t.Enabled; } catch { return null; } } }
    public override bool IsApplied => (_enabled ??= Enabled) == false;
    public override JsonNode Read() => new JsonObject { ["enabled"] = Enabled ?? throw new InvalidOperationException($"the task {TaskPath} can't be read") };

    public override JsonNode Apply()
    {
        var before = Read();
        dynamic t = Find()!; _enabled = null; t.Enabled = false;
        return before;
    }

    public override void Restore(JsonNode before)
    {
        dynamic? t = Find(); _enabled = null;
        if (t != null) t.Enabled = (bool)before["enabled"]!;
        else if (!Elevation.IsAdmin) throw new InvalidOperationException($"task {TaskPath} needs administrator rights to put back");   // without them a task can look gone
    }   // gone, as administrator: removed with its app, nothing left to put back

    public override string Describe() => $"task {TaskPath} -> disabled";
}

/// A program that starts with Windows, switched off the way Task Manager's Startup tab does it (the StartupApproved flag): the entry itself stays,
/// so Task Manager shows it as Disabled and can turn it back on too.
public sealed class StartupOp : Op
{
    public RegistryHive Hive { get; }
    public string ApprovedKey { get; }   // ...\Explorer\StartupApproved\Run | Run32 | StartupFolder
    public string Name { get; }

    public StartupOp(RegistryHive hive, string approvedKey, string name) { Hive = hive; ApprovedKey = approvedKey; Name = name; Admin = hive == RegistryHive.LocalMachine; }

    public override bool IsApplied { get { using var k = Base(Hive).OpenSubKey(ApprovedKey); return k?.GetValue(Name) is byte[] { Length: > 0 } b && (b[0] & 1) == 1; } }   // odd first byte = disabled

    public override JsonNode Read() { using var k = Base(Hive).OpenSubKey(ApprovedKey); return k == null ? new JsonObject { ["exists"] = false } : RegOp.Snapshot(k, Name); }

    public override JsonNode Apply()
    {
        var before = Read();
        using var k = Base(Hive).CreateSubKey(ApprovedKey, true);
        var v = new byte[12]; v[0] = 3; BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(v, 4);   // 03 00 00 00 + when it was disabled
        k.SetValue(Name, v, RegistryValueKind.Binary);
        return before;
    }

    public override void Restore(JsonNode before) { using var k = Base(Hive).CreateSubKey(ApprovedKey, true); RegOp.Put(k, Name, before); }
    public override string Describe() => $"startup '{Name}' -> disabled";
}

/// A Store app that starts with Windows (Teams, Phone Link...): its startup task's State value. 0 never switched on, 1 off by the user, 2 on,
/// 3 off by policy, 4 on by policy (which nothing here can change).
public sealed class AppStartupOp : Op
{
    public string Key { get; }
    public AppStartupOp(string key) { Key = key; }
    public int? State { get { using var k = Base(RegistryHive.CurrentUser).OpenSubKey(Key); return k?.GetValue("State") as int?; } }
    public override bool IsApplied => State is 0 or 1 or 3;
    public override JsonNode Read() { using var k = Base(RegistryHive.CurrentUser).OpenSubKey(Key); return k == null ? new JsonObject { ["exists"] = false } : RegOp.Snapshot(k, "State"); }
    public override JsonNode Apply() { var b = Read(); using var k = Base(RegistryHive.CurrentUser).CreateSubKey(Key, true); k.SetValue("State", 1, RegistryValueKind.DWord); return b; }
    public override void Restore(JsonNode before) { using var k = Base(RegistryHive.CurrentUser).CreateSubKey(Key, true); RegOp.Put(k, "State", before); }
    public override string Describe() => $"app startup task {Key} -> off";
}

/// A preinstalled Store app removed for this user (its data goes with it). Undo registers it again if Windows still has its files; otherwise it has to
/// come from the Microsoft Store, and the change stays in the undo log until the app is really back.
public sealed class AppxOp : Op
{
    public string Package { get; }   // the package Name, e.g. Clipchamp.Clipchamp
    public static HashSet<string> Installed = new(StringComparer.OrdinalIgnoreCase);   // filled by the scan
    public static Dictionary<string, string> Families = new(StringComparer.OrdinalIgnoreCase);
    public static readonly HashSet<string> Retired = new(StringComparer.OrdinalIgnoreCase) { "Microsoft.549981C3F5F10", "Microsoft.SkypeApp", "Microsoft.MixedReality.Portal" };   // no longer in the Store

    /// Runs one PowerShell line, returns its exit code. The self-test puts a pretend one here.
    public static Func<string, int> PowerShell = script => Run("powershell.exe", $"-NoProfile -Command \"{script}\"");
    /// Store pages of apps the last undo couldn't bring back by itself.
    public static readonly List<string> StorePages = new();

    public AppxOp(string package) { Package = package; }
    /// For a row that can't wait for the app scan: its own quick look, its family name, and another way the thing can be off already.
    public Func<bool>? Have { get; init; }
    public string Family { get; init; } = "";
    public Func<bool>? OffAnyway { get; init; }
    public bool Present => Have?.Invoke() ?? Installed.Contains(Package);
    public override bool IsApplied => !Present || OffAnyway?.Invoke() == true;

    public override JsonNode Read() => new JsonObject { ["family"] = Families.TryGetValue(Package, out var f) ? f : Family };

    /// Is the app registered for this user? Read from the registry: instant, where the scan takes seconds.
    public static bool Registered(string package)
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return k?.GetSubKeyNames().Any(n => n.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase)) == true;
    }

    // names also come back from changes.json, which anyone using this account can edit, and DeskTune may be running as administrator
    private static bool Safe(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9._-]+$");
    private bool Gone() => PowerShell($"if (Get-AppxPackage -Name '{Package}') {{ exit 1 }} else {{ exit 0 }}") == 0;

    public override JsonNode Apply()
    {
        if (!Safe(Package)) throw new InvalidOperationException("not an app name");
        var before = Read();
        if (PowerShell($"Get-AppxPackage -Name '{Package}' | Remove-AppxPackage") != 0 && !Gone()) throw new InvalidOperationException($"Windows refused to remove {Package}.");
        Installed.Remove(Package);
        return before;
    }

    public override void Restore(JsonNode before)
    {
        string family = (string?)before["family"] ?? "";
        if (!Safe(Package)) throw new InvalidOperationException("not an app name");
        string register = Safe(family) ? $"if (-not (Get-AppxPackage -Name '{Package}')) {{ Add-AppxPackage -RegisterByFamilyName -MainPackage '{family}' }}; " : "";
        if (PowerShell($"$ErrorActionPreference='SilentlyContinue'; {register}if (Get-AppxPackage -Name '{Package}') {{ exit 0 }} else {{ exit 1 }}") == 0) { Installed.Add(Package); return; }
        if (Retired.Contains(Package)) throw new InvalidOperationException("Microsoft has retired this app, so it can't be reinstalled");
        StorePages.Add(family.Length > 0 ? "ms-windows-store://pdp/?PFN=" + family : "ms-windows-store://search/?query=" + Uri.EscapeDataString(Package));
        throw new InvalidOperationException("not back yet: install it from the Microsoft Store");
    }

    /// One app to fetch: show its Store page. Several: none, rather than page after page (the message names them).
    public static void OpenStorePage()
    {
        if (StorePages.Count == 1) try { Process.Start(new ProcessStartInfo(StorePages[0]) { UseShellExecute = true }); } catch { }
        StorePages.Clear();
    }

    public override string Describe() => $"remove app {Package}";

    /// One PowerShell call lists every installed package (name and family) for the current user.
    public static void Scan()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"Get-AppxPackage | ForEach-Object { $_.Name + '|' + $_.PackageFamilyName }\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!; string text = p.StandardOutput.ReadToEnd(); p.WaitForExit(30000);
            var inst = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var fam = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            { var parts = line.Split('|'); if (parts.Length == 2) { inst.Add(parts[0]); fam[parts[0]] = parts[1]; } }
            Installed = inst; Families = fam;
        }
        catch { }
    }
}
