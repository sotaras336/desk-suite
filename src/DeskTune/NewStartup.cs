using System.IO;

namespace DeskTune;

/// "Warn when an app adds itself to startup". known-startup.txt lists what already started with Windows when the warning was switched on;
/// the file being there is the switch (DeskBar reads that too, startupwatch.cpp). A line is never dropped, so an updater that removes and
/// rewrites its entry isn't new.
public static class NewStartup
{
    public static string File => Path.Combine(Path.GetDirectoryName(Log.File)!, "known-startup.txt");
    static readonly HashSet<string> Desk = new(StringComparer.OrdinalIgnoreCase) { "DeskBar", "DeskDrawer", "DeskMode", "DeskTune" };
    static bool _wanted;

    public static bool Enabled => System.IO.File.Exists(File);

    /// One app, one line: a new version number or path is the same entry.
    public static string Key(Tweak t) => Catalogue.Unversioned(t.Id);

    public static bool Starts(Tweak t) => t.Starter || t.Category == "Starts with Windows";

    public static string Name(Tweak t) => t.Title.Replace("Don't start ", "").Replace(" with Windows", "").Replace("Turn off ", "");

    /// Switched on, and not there when last looked.
    public static List<Tweak> Find(IEnumerable<Tweak> all, ISet<string> known) =>
        all.Where(t => Starts(t) && !t.IsApplied && !known.Contains(Key(t)) && !t.Processes.Any(Desk.Contains)).ToList();

    public static HashSet<string> Read() => new(System.IO.File.ReadAllLines(File), StringComparer.OrdinalIgnoreCase);

    /// Everything that starts now counts as known from here on.
    public static void Remember(IEnumerable<Tweak> all)
    {
        var known = Enabled ? Read() : new(StringComparer.OrdinalIgnoreCase);
        foreach (var t in all)
            if (Starts(t) && t.Ops[0] is not AppStartupOp { State: 0 }) known.Add(Key(t));   // a Store app never switched on doesn't start yet
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllLines(File + ".tmp", known); System.IO.File.Move(File + ".tmp", File, true);   // never half a list: that would call every app new
    }

    /// The switch. Turning it on saves today's list without saying anything about it.
    public static async Task Set(bool on)
    {
        _wanted = on;
        if (on) { var all = await Task.Run(Catalogue.Build); if (_wanted) Remember(all); }
        else System.IO.File.Delete(File);
        Watch.Enabled = Watch.Enabled;   // the sign-in entry is there while either switch is on
    }
}
