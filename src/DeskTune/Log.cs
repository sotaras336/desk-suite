using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DeskTune;

/// Every change DeskTune makes, with what was there before, in %LOCALAPPDATA%\DeskTune\changes.json: so any switch, or everything,
/// can be put back later, even after a restart or a new version. Only changes DeskTune made itself can be undone by it.
public static class Log
{
    public static string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskTune", "changes.json");
    private static JsonArray? _entries;
    private static JsonArray Entries => _entries ??= Load();

    /// Guards the list: the changes run on a worker thread while the window reads Count and Touched.
    private static readonly object Gate = new();

    /// This run's list came from changes.json.bak because changes.json could not be read.
    public static bool Recovered { get; private set; }

    /// When the list in memory and the file last agreed. The sign-in note's "Turn it off" writes while a window may be open:
    /// without reading again, that window's next save would drop the note's change from the undo list.
    private static DateTime _stamp;
    private static void Refresh() { lock (Gate) if (_entries != null && System.IO.File.Exists(File) && System.IO.File.GetLastWriteTimeUtc(File) != _stamp) _entries = null; }

    private static JsonArray Load()
    {
        _stamp = System.IO.File.GetLastWriteTimeUtc(File);
        if (!System.IO.File.Exists(File)) return new JsonArray();
        string? text = null;
        for (int i = 0; text == null && i < 5; i++) try { text = System.IO.File.ReadAllText(File); } catch (IOException) { Thread.Sleep(100); } catch { break; }   // a moment ago another DeskTune (the one that restarted as administrator) was still writing it
        try { if (text != null && JsonNode.Parse(text) is JsonArray a) return a; } catch { }
        // Unreadable (cut short by a crash, a full disk...): it used to be replaced by an empty list at the next change, and every undo was lost for good.
        // Kept aside instead, so the old changes can still be recovered by hand.
        try { System.IO.File.Copy(File, File + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json", true); } catch { }
        // ...and the copy from the save before (changes.json.bak) takes its place: at most the last change is missing from the undo list, not all of them.
        try { if (JsonNode.Parse(System.IO.File.ReadAllText(File + ".bak")) is JsonArray b) { Recovered = true; return b; } } catch { }
        return new JsonArray();
    }

    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        try { if (System.IO.File.Exists(File) && JsonNode.Parse(System.IO.File.ReadAllText(File)) is JsonArray) System.IO.File.Copy(File, File + ".bak", true); } catch { }   // only a good file becomes the spare copy
        string tmp = File + ".tmp"; System.IO.File.WriteAllText(tmp, Entries.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); System.IO.File.Move(tmp, File, true);
        _stamp = System.IO.File.GetLastWriteTimeUtc(File);
    }

    /// True if DeskTune has changed this switch and not undone it yet.
    public static bool Touched(string id) { lock (Gate) return Entries.OfType<JsonObject>().Any(e => (string?)e["id"] == id && !(bool)(e["undone"] ?? false)); }
    /// Switches changed, not entries: one that was switched off again after coming back on has two entries.
    public static int Count { get { lock (Gate) return Entries.OfType<JsonObject>().Where(e => !(bool)(e["undone"] ?? false)).Select(e => (string?)e["id"]).Distinct().Count(); } }

    /// True if an app DeskTune removed hasn't been put back.
    public static bool TouchedApps { get { lock (Gate) return Entries.OfType<JsonObject>().Any(e => ((string?)e["id"])?.StartsWith("app:") == true && !(bool)(e["undone"] ?? false)); } }

    /// DeskTune switched this off and it is on again (Windows, an update or an app turned it back).
    public static bool Reverted(Tweak t)
    {
        if (t.IsApplied) return false;
        if (t.Starter) return Touched(t.Id);   // an updater comes back under a new version's name, so the recorded one may be gone
        HashSet<string> made;
        lock (Gate) made = Entries.OfType<JsonObject>().Where(e => (string?)e["id"] == t.Id && !(bool)(e["undone"] ?? false))
            .SelectMany(e => e["steps"]!.AsArray().OfType<JsonObject>()).Where(s => !(bool)(s["undone"] ?? false)).Select(s => s["op"]!.ToJsonString()).ToHashSet();
        return made.Count > 0 && t.Ops.Any(o => !o.IsApplied && made.Contains(Ref(o).ToJsonString()));
    }

    /// Applies the switch's changes that aren't in effect yet, recording each one before it happens.
    public static void Apply(Tweak t)
    {
        Refresh();
        var steps = new JsonArray();
        var entry = new JsonObject { ["id"] = t.Id, ["title"] = t.Title, ["when"] = DateTime.Now.ToString("s"), ["steps"] = steps };
        foreach (var op in t.Ops.Where(o => !o.IsApplied))
        {
            var step = new JsonObject { ["op"] = Ref(op), ["before"] = op.Read() };
            try
            {
                lock (Gate) { if (steps.Count == 0) Entries.Add(entry); steps.Add(step); Save(); }   // on disk BEFORE the change: DeskTune ending halfway can't lose the undo
                op.Apply();
            }
            catch
            {
                lock (Gate) if (!op.IsApplied) { steps.Remove(step); if (steps.Count == 0) Entries.Remove(entry); try { Save(); } catch { } }   // it didn't happen: nothing to undo
                throw;
            }
        }
    }

    /// A failed change in plain words: Windows' own "Attempted to perform an unauthorized operation." tells nobody anything.
    public static string Why(Exception ex) => ex is UnauthorizedAccessException or System.Security.SecurityException ? "Windows protects this setting and didn't allow the change" : ex.Message.TrimEnd('.');

    /// Puts back the most recent changes made for this switch. Throws, after trying all of them, if any couldn't be put back.
    public static void Undo(string id)
    {
        var failed = UndoEntries(e => (string?)e["id"] == id);
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("; ", failed.Select(f => f.Why)));
    }

    /// Everything DeskTune ever changed, newest first. Returns what couldn't be put back ("title: reason"); the rest is put back anyway.
    public static List<string> UndoAll() => UndoEntries(_ => true).Select(f => $"{f.Title} ({f.Why})").ToList();

    /// One change that fails (a machine-wide one without administrator rights, a key Windows locked) used to stop the whole undo, and what had already been
    /// put back was never written down, so it showed as still changed. Now every entry gets its turn and the log is always saved.
    private static List<(string Title, string Why)> UndoEntries(Func<JsonObject, bool> which)
    {
        Refresh();
        List<JsonObject> todo; lock (Gate) todo = Entries.OfType<JsonObject>().Where(e => which(e) && !(bool)(e["undone"] ?? false)).Reverse().ToList();
        var failed = new List<(string, string)>();
        try
        {
            foreach (var e in todo)
            {
                try { UndoEntry(e); }
                catch (Exception ex) { failed.Add(((string?)e["title"] ?? (string?)e["id"] ?? "?", Why(ex))); }
                lock (Gate) Save();   // after each one, so closing halfway keeps what was already put back
            }
        }
        finally { lock (Gate) Save(); }
        return failed;
    }

    private static void UndoEntry(JsonObject e)
    {
        List<JsonObject> steps; lock (Gate) steps = e["steps"]!.AsArray().OfType<JsonObject>().Where(s => !(bool)(s["undone"] ?? false)).Reverse().ToList();
        var failed = new List<string>();
        foreach (var s in steps)   // every step gets its turn: one that fails doesn't leave the rest changed
            try { FromRef(s["op"]!.AsObject()).Restore(s["before"]!); lock (Gate) s["undone"] = true; }   // not put back twice: you may have changed it since
            catch (Exception ex) { failed.Add(Why(ex)); }
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("; ", failed.Distinct()));
        lock (Gate) { e["undone"] = true; e["undoneWhen"] = DateTime.Now.ToString("s"); }
    }

    // ops are stored by what they touch, not by their place in the list, so undo still works if the list changes between versions
    private static JsonObject Ref(Op op) => op switch
    {
        RegOp r => new() { ["type"] = "reg", ["hive"] = r.Hive.ToString(), ["key"] = r.Key, ["name"] = r.Name },
        ServiceOp s => new() { ["type"] = "svc", ["name"] = s.Name },
        StartupOp s => new() { ["type"] = "startup", ["hive"] = s.Hive.ToString(), ["key"] = s.ApprovedKey, ["name"] = s.Name },
        AppStartupOp a => new() { ["type"] = "appstartup", ["key"] = a.Key },
        AppxOp a => new() { ["type"] = "appx", ["package"] = a.Package },
        TaskOp t => new() { ["type"] = "task", ["path"] = t.TaskPath },
        _ => throw new NotSupportedException(op.GetType().Name),
    };

    private static Op FromRef(JsonObject r) => (string)r["type"]! switch
    {
        "reg" => new RegOp(Enum.Parse<RegistryHive>((string)r["hive"]!), (string)r["key"]!, (string)r["name"]!, 0),
        "svc" => new ServiceOp((string)r["name"]!),
        "startup" => new StartupOp(Enum.Parse<RegistryHive>((string)r["hive"]!), (string)r["key"]!, (string)r["name"]!),
        "appstartup" => new AppStartupOp((string)r["key"]!),
        "appx" => new AppxOp((string)r["package"]!),
        "task" => new TaskOp((string)r["path"]!),
        var t => throw new NotSupportedException(t),
    };
}
