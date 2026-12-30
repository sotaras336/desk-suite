using System.IO;
using System.Text.Json;

namespace DeskDrawer;

/// What DeskDrawer remembers between runs: the open tabs and the window size. %LOCALAPPDATA%\DeskDrawer\settings.json
public sealed class Settings
{
    public List<string> Tabs { get; set; } = new();
    public int ActiveTab { get; set; }
    public double Width { get; set; } = 1320;
    public double Height { get; set; } = 760;
    public bool Maximized { get; set; }
    public string Theme { get; set; } = DeskDrawer.Theme.Default;
    public bool ShowHidden { get; set; }
    public bool CatchExplorer { get; set; } = true;   // also take over folders from apps that start File Explorer themselves (ExplorerCatch.cs)
    public bool OpenPhone { get; set; }   // a plugged-in phone opens here by itself (off by default, needs KeepReady)
    public bool CloudMarks { get; set; } = true;   // View > OneDrive marks: the state badge on files in OneDrive
    public bool TickBoxes { get; set; }   // View > Tick boxes: a box on each item to pick several by tapping (off by default)
    public List<double>? ColumnWidths { get; set; }   // the details view's Name, Date modified, Type, Size, as you left them
    internal bool WidthsChanged;   // resized here since the last save; otherwise the file's (another window's) widths are kept
    public bool KeepReady { get; set; } = true;   // closing hides the window and the process stays, started at sign-in: folders open in ~0.5 s instead of ~2.5 s
    public double ScrollSpeed { get; set; } = 1;   // Settings > Speed > Scrolling: times the wheel or touchpad movement
    public bool Gpu { get; set; }   // graphics-card rendering: smoother on huge screens, but the driver adds ~85 MB; off = software rendering
    public string ViewMode { get; set; } = "Details";   // Details, List, Tiles, Icons
    public int IconSize { get; set; } = 96;
    public string GroupBy { get; set; } = "";   // "", Name, Type, Date modified, Size
    public double Zoom { get; set; } = 1.0;
    /// Sidebar entries the user unpinned (their tags: shell:ThisPC, bin:, net:...). They stay reachable from the address bar.
    public List<string> HiddenSidebar { get; set; } = new();
    /// The order of the pinned folders (Quick access) in the sidebar and on Home, by path; pins not listed (new ones) come after.
    public List<string> QuickOrder { get; set; } = new();
    /// The order of the sidebar's top-level entries (Home, Recent, Quick access, This PC...), by tag; entries not listed keep their own slot.
    public List<string> SidebarOrder { get; set; } = new();
    public bool ShortcutsMade { get; set; }   public bool TakeOverDialogs { get; set; }   // other apps' Open / Save windows are answered by DeskDrawer's picker (off by default)
    /// Each folder's own view (sort, grouping, layout), like File Explorer remembers them. Keys are lower-case paths.
    public Dictionary<string, FolderView> Folders { get; set; } = new();
    public bool PreviewOpen { get; set; } = true;
    public double PreviewWidth { get; set; } = 320;
    public string SortKey { get; set; } = "Name";
    public bool SortAscending { get; set; } = true;
    /// Split view (MainWindow.Split.cs): the number of the tab on the other side (-1 = off), whether you were working on the right-hand side, and the left side's share of the width.
    public int SplitWith { get; set; } = -1;
    public bool SplitRight { get; set; }
    public double SplitShare { get; set; } = 0.5;
    /// Self-tests that drive a real window set this, so they never overwrite your own tabs and folder views.
    internal static bool NoSave;

    private static string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "settings.json");

    private static Settings? _loaded;

    /// The self-test's own file, so it neither reads nor writes yours.
    internal static void UseOwnFile(string file) { FilePath = file; _loaded = null; }
    internal static string Folder => Path.GetDirectoryName(FilePath)!;

    internal static Action StartWatcher = () => System.Diagnostics.Process.Start(Environment.ProcessPath!, "--background");   // the self-test stands in

    /// "Key=value" from the Desk settings window while DeskDrawer isn't running: written to the file, plus what each switch does outside it.
    public static void ApplyOffline(IEnumerable<string> kvs)
    {
        var s = Load();
        foreach (var kv in kvs)
        {
            int eq = kv.IndexOf('='); if (eq < 0) continue; string k = kv[..eq], v = kv[(eq + 1)..]; bool on = v == "1";
            switch (k)
            {
                case "Default": try { DefaultApp.Set(on, Environment.ProcessPath!); } catch { } break;
                case "TakeOverDialogs": s.TakeOverDialogs = on; break;
                case "CatchExplorer": s.CatchExplorer = on; break;
                case "ShowHidden": s.ShowHidden = on; break;
                case "KeepReady": s.KeepReady = on; Setup.StartAtSignIn(on); if (!on) try { PhoneAutoPlay.Set(false); } catch { } break;   // nobody watches any more: Windows gets its choice back
                case "ScrollSpeed": if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sp)) s.ScrollSpeed = sp; break;
                case "Gpu": s.Gpu = on; break;
                case "TickBoxes": s.TickBoxes = on; break;
                case "CloudMarks": s.CloudMarks = on; break;
                case "OpenPhone": s.OpenPhone = on; if (!on) try { PhoneAutoPlay.Set(false); } catch { } break;
            }
        }
        s.Save();
        // switched on while nothing runs: the kept-ready copy is what watches, so it is started now rather than at the next sign-in
        if (s.OpenPhone && s.KeepReady && kvs.Any(k => k is "OpenPhone=1" or "KeepReady=1")) try { StartWatcher(); } catch { }
    }

    /// Read once per process: App and the window share it.
    public static Settings Load() => _loaded ??= Read();

    private static Settings Read()
    {
        // DeskDrawer used to be Dexplorer: the first time, bring its settings (tabs, views, theme) over and make the shortcuts under the new name
        string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dexplorer", "settings.json");
        if (!File.Exists(FilePath) && File.Exists(old))
            try { var s = JsonSerializer.Deserialize(File.ReadAllText(old), SettingsJson.Default.Settings) ?? new(); s.ShortcutsMade = false; s.Save(); return s; } catch { }
        return ReadFrom(FilePath, out _);
    }

    /// settings.json, else settings.json.bak (the copy from the save before). A file that can't be read (cut short by a crash or a full disk, zeros after
    /// a power cut, a sync tool's half-written copy) is kept aside as .unreadable and the spare copy is used, so tabs and folder views survive. A file
    /// another program holds open (antivirus, OneDrive at sign-in) is tried again for half a second: it used to give the defaults, which the next
    /// save then wrote over everything. recovered: the spare copy (or the defaults, with the real file kept aside) was used.
    internal static Settings ReadFrom(string file, out bool recovered)
    {
        recovered = false; string bak = file + ".bak";
        if (!File.Exists(file))
        {
            if (TryRead(bak, out var spare, out _)) { recovered = true; return spare!; }
            return new();
        }
        if (TryRead(file, out var s, out bool locked)) return s!;
        recovered = true;
        if (!locked) try { File.Copy(file, file + ".unreadable", true); } catch { }
        if (TryRead(bak, out var b, out _)) { if (!locked) try { File.Copy(bak, file, true); } catch { } return b!; }
        if (locked) _keepAside = file;   // the real file may be fine: never write the defaults over it without a copy
        return new();
    }

    private static string? _keepAside;

    private static bool TryRead(string file, out Settings? s, out bool locked)
    {
        s = null; locked = false; if (!File.Exists(file)) return false;
        for (int i = 0; i < 5; i++)
        {
            try { s = JsonSerializer.Deserialize(File.ReadAllText(file), SettingsJson.Default.Settings); locked = false; return s != null; }   // "null" in the file counts as unreadable
            catch (JsonException) { return false; }
            catch (IOException) { locked = true; Thread.Sleep(100); }
            catch { return false; }
        }
        return false;
    }

    public void Save() => SaveTo(FilePath);

    internal void SaveTo(string file)
    {
        if (NoSave) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (_keepAside == file) { try { File.Copy(file, file + ".unreadable", true); } catch { } _keepAside = null; }
            List<double>? kept = null;
            if (TryRead(file, out var disk, out _))
            {
                if (!WidthsChanged && disk!.ColumnWidths?.All(double.IsFinite) == true) kept = disk.ColumnWidths;
                try { File.Copy(file, file + ".bak", true); } catch { }   // only a good file becomes the spare copy
            }
            var mine = ColumnWidths; ColumnWidths = kept ?? mine;   // written, not taken over: the columns on screen here stay as they are
            var tmp = file + ".tmp";
            try { File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsJson.Default.Settings)); } finally { ColumnWidths = mine; }
            File.Move(tmp, file, true); WidthsChanged = false;
        }
        catch { }
    }
}

/// Reader and writer generated at build time: the reflection-based default cost ~0.1 s of compiling at every launch.
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(Settings))]
internal partial class SettingsJson : System.Text.Json.Serialization.JsonSerializerContext { }

public sealed class FolderView
{
    public string Sort { get; set; } = "Name";
    public bool Asc { get; set; } = true;
    public string Group { get; set; } = "";
    public string Mode { get; set; } = "Details";
    public int Icon { get; set; } = 96;
}
