using System.IO;
using System.Windows;

namespace DeskDrawer;

public partial class App : Application
{
    /// DeskDrawer.exe [folder ...]  [--theme id]  [--snapshot out.png]  [--selftest report.txt]
    public static string? ForcedTheme, SnapshotFile, UiTest;   // --uitest report.txt: drive the real window (MainWindow.Test.cs)
    public static string? Bounds;   // --bounds x,y,w,h: where a Side by side window goes (screen pixels)
    public static string? ForcedView;   // --view Details|List|Tiles|Icons, for snapshots
    public static string? SelectName;   // --select name: with --snapshot, select that item first (to photograph the preview pane)
    public static bool ShowMenu, BgMenu;   // --bgmenu: photograph the menu of empty space   // --showmenu: with --snapshot, also open the right-click menu on the first item and photograph it
    public static readonly List<string> StartPaths = new();
    /// Background: started at sign-in (--background), drawn once out of sight and hidden. Resident: this is the window that stays ready
    /// when closed (not a Ctrl+N window or a test run). Quitting: really exit (Windows shutting down, Setup replacing this copy).
    public static bool Background, Resident, Quitting;
    internal static bool PlainWindow;   // Program: like --new-window, when the copy kept ready never got its window up (WPF reads the command line, not Main's args)

    /// Ends the process for an update or an uninstall, after any copy or move has finished (Setup waits for it).
    public static void QuitWhenIdle()
    {
        Quitting = true;
        if (Jobs.Busy) { foreach (Window w in Current.Windows) if (w is not JobWindow) w.Hide(); Jobs.WhenIdle(QuitWhenIdle); return; }
        Instance.Release();   // first: whatever happens while closing, the next start opens a window of its own
        _ = Task.Delay(10_000).ContinueWith(_ => Program.Leave(0));   // closing itself stuck: an update still gets the file back
        foreach (var w in Current.Windows.OfType<MainWindow>().ToList()) w.Close();
        Current.Shutdown();   // Shutdown too: a hidden helper window (the dialog button, the picker) would keep the process, and the exe locked, after Close()
    }

    /// Windows passes a drive as "C:\" in quotes, which arrives as C:" (the backslash escapes the quote).
    internal static string CleanPath(string a) { a = a.Trim('"'); return a.Length == 2 && a[1] == ':' ? a + "\\" : a; }

    /// An antivirus got in the way (ExplorerCatch): switch that part off and say so.
    private static void CatchSwitchedOff(Settings st, string why)
    {
        if (!st.CatchExplorer) return;
        st.CatchExplorer = false; st.Save();
        var w = new JobWindow(IntPtr.Zero, "DeskDrawer") { Topmost = true };
        w.Ask("Folders from some apps open in File Explorer again", JobWindow.Body(why + " So DeskDrawer no longer takes over folders from apps that start File Explorer themselves. To turn it back on: Settings, DeskDrawer, \"Also for apps that start File Explorer\"."), new[] { "OK" }, 0, 0)
            .ContinueWith(_ => w.Dispatcher.BeginInvoke(w.Finish));
    }

    /// One-off errors used to close the app without a trace. Now they are written to crash.log; an error in the window itself no longer closes it
    /// (after 20 in one run it is let through: something is really broken).
    private void CrashNet(string app)
    {
        string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), app); int n = 0;
        // "fatal" entries (the app closed) are what DeskBar offers to send with Report a bug at its next start (bugreport.cpp); the build and Windows
        // version are on the same line, so a report says which copy crashed. Kept under 256 KB: only the newest part is ever read.
        string head = $"{app} build {Updater.SelfBuilt ?? "?"}, Windows {Environment.OSVersion.Version}";
        void W(string kind, object? ex)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir); string f = System.IO.Path.Combine(dir, "crash.log");
                if (new System.IO.FileInfo(f) is { Exists: true, Length: > 256 * 1024 }) { string all = System.IO.File.ReadAllText(f); System.IO.File.WriteAllText(f, all[^Math.Min(all.Length, 128 * 1024)..]); }
                System.IO.File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {kind}  {head}\r\n{ex}\r\n\r\n");
            }
            catch { }
        }
        DispatcherUnhandledException += (_, a) => { W("window", a.Exception); if (++n <= 20) a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { W("fatal", a.ExceptionObject); if (Resident) try { PhoneAutoPlay.Set(false); } catch { } };   // nobody left to open a phone: Windows does it again
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, a) => { W("task", a.Exception); a.SetObserved(); };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e); 
        A11y.Init();   // keyboard, screen readers, high contrast, text size (A11y.cs)
        string? selfTest = null; bool newWindow = PlainWindow;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--theme" && i + 1 < e.Args.Length) ForcedTheme = e.Args[++i];
            else if (e.Args[i] == "--snapshot" && i + 1 < e.Args.Length) SnapshotFile = e.Args[++i];
            else if (e.Args[i] == "--selftest" && i + 1 < e.Args.Length) selfTest = e.Args[++i];
            else if (e.Args[i] == "--showmenu") ShowMenu = true;
            else if (e.Args[i] == "--bgmenu") { ShowMenu = true; BgMenu = true; }
            else if (e.Args[i] == "--select" && i + 1 < e.Args.Length) SelectName = e.Args[++i];
            else if (e.Args[i] == "--view" && i + 1 < e.Args.Length) ForcedView = e.Args[++i];
            else if (e.Args[i] == "--new-window") newWindow = true;
            else if (e.Args[i] == "--bounds" && i + 1 < e.Args.Length) Bounds = e.Args[++i];
            else if (e.Args[i] == "--uitest" && i + 1 < e.Args.Length) { UiTest = e.Args[++i]; newWindow = true; }
            else if (e.Args[i] == "--background") Background = true;
            else if (e.Args[i] == "--default" && i + 1 < e.Args.Length) { DefaultApp.Set(e.Args[++i] == "on", Environment.ProcessPath!); Shutdown(0); return; }
            else if (!e.Args[i].StartsWith("--")) StartPaths.Add(CleanPath(e.Args[i]));
        }
        if (selfTest != null) { Shutdown(SelfTest.Run(selfTest)); return; }
        for (int i = 0; i + 1 < e.Args.Length; i++) if (e.Args[i] == "--dialogtest") { Shutdown(SelfTest.DialogTest(e.Args[i + 1])); return; } else if (e.Args[i] == "--pickenter") { Theme.Load(Settings.Load().Theme); Theme.Apply(); Shutdown(SelfTest.PickEnter(e.Args[i + 1])); return; } else if (e.Args[i] == "--pickshot") { Theme.Load(Settings.Load().Theme); Theme.Apply(); Shutdown(SelfTest.PickShot(e.Args[i + 1])); return; } else if (e.Args[i] == "--settingsshot") { App.SnapshotFile = e.Args[i + 1]; Theme.Load(ForcedTheme ?? Settings.Load().Theme); Theme.Apply(); Shutdown(SelfTest.SettingsShot(e.Args[i + 1])); return; } else if (e.Args[i] == "--picktest") { Theme.Load(Settings.Load().Theme); Theme.Apply(); Shutdown(SelfTest.PickTest(e.Args[i + 1])); return; }
        for (int i = 0; i + 1 < e.Args.Length; i++) if (e.Args[i] == "--phonetest") { Shutdown(SelfTest.PhoneTest(e.Args[i + 1])); return; }
        for (int i = 0; i + 1 < e.Args.Length; i++) if (e.Args[i] == "--catchtest")
        {
            var report = e.Args[i + 1];
            void Say(string line) => System.IO.File.AppendAllText(report, $"{DateTime.Now:HH:mm:ss.fff}  {line}\n");
            Settings.UseOwnFile(report + ".dir\\settings.json"); System.IO.Directory.CreateDirectory(Settings.Folder);   // never your settings or notes
            if (e.Args.Contains("--refuse")) ExplorerCatch.StandInRefusal();   // stands in for an antivirus
            ExplorerCatch.Start(Dispatcher, () => true, got => { Say(string.Join("|", got)); if (!got[0].Contains(@"\probe\")) Instance.HandOff(got); }, why => Say("SWITCHED OFF: " + why));
            var end = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) }; end.Tick += (_, _) => Shutdown(0); end.Start(); return;
        }
        for (int i = 0; i + 1 < e.Args.Length; i++) if (e.Args[i] == "--makeicon") { IconMaker.Make(e.Args[i + 1]); Shutdown(0); return; }
        if (e.Args.Contains("--shortcuts")) { Shortcuts.Make(); Shutdown(0); return; }
        if (e.Args.Length >= 2 && e.Args[0] == "--set")   // from the Desk settings window (DeskBar)
        {
            var sets = e.Args.Skip(1).Select(a => "--set " + a).ToList();
            if (!Instance.HandOff(sets)) Settings.ApplyOffline(e.Args.Skip(1));
            Shutdown(0); return;
        }
        var st = Settings.Load();
        if (Background && !st.KeepReady) { Shutdown(0); return; }
        if (!st.Gpu) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;   // measured: 200 MB with the GPU, 115 MB without
        if (ForcedTheme == null) SharedTheme.First();   // nothing ever chosen: Windows' app mode, once
        Theme.Load(ForcedTheme ?? SharedTheme.Read() ?? st.Theme);   // the suite's one theme first (DeskBar may have changed it)
        Theme.Apply();
        if (SnapshotFile == null) try { DefaultApp.MigrateFromDexplorer(Environment.ProcessPath!); if (DefaultApp.IsOn) { DefaultApp.AutoPlay(true, Environment.ProcessPath!); if (string.Equals(Environment.ProcessPath, Setup.Exe, StringComparison.OrdinalIgnoreCase)) { DefaultApp.Places(true, Environment.ProcessPath!); DefaultApp.Verbs(true, Environment.ProcessPath!); } }   /* only the installed copy: a test build must not point the desktop icons at itself */ } catch { }   // the second: installs that switched folders on before AutoPlay was covered
        if (!st.ShortcutsMade && SnapshotFile == null) { Shortcuts.Make(); st.ShortcutsMade = true; st.Save(); }   // first run: a Start Menu and a Desktop entry, so it is one click away
        bool test = SnapshotFile != null;
        Resident = !test && !newWindow;
        SessionEnding += (_, _) => Quitting = true;
        if (Resident && ForcedTheme == null) WatchSharedTheme();
        if (UiTest == null) CrashNet("DeskDrawer");   // a test run must still fail loudly
        var w = new MainWindow(); w.Show();
        if (Bounds != null) { void Placed(object? s, EventArgs a) { w.ContentRendered -= Placed; w.PlaceAt(Bounds); } w.ContentRendered += Placed; w.PlaceAt(Bounds); }   // again once drawn: the window restores its remembered size while loading
        if (UiTest != null) { w.RunUiTest(UiTest); return; }
        if (!test) { if (Resident) Instance.Listen(w.OpenFromOutside);   /* only the resident copy takes folder hand-offs: a --new-window copy used to grab them when the resident was not running, then crashed once its window was closed */ if (Resident) { DialogSwitch.TakeOver = st.TakeOverDialogs; DialogSwitch.Start(w.FoldersToOffer); } }   /* only the resident copy watches Save / Open dialogs: a --new-window or test copy put its own DeskDrawer folders button under them too */
        if (Resident && string.Equals(Environment.ProcessPath, Setup.Exe, StringComparison.OrdinalIgnoreCase)) ExplorerCatch.Start(Dispatcher, () => DefaultApp.IsOn && st.CatchExplorer, w.OpenFromOutside, why => CatchSwitchedOff(st, why));   // apps that start explorer.exe themselves
        SessionEnding += (_, _) => ExplorerCatch.Settle();
        if (Resident) w.ResumePhoneEdits();   // phone files edited but not sent before the last quit
        if (Resident) Setup.StartAtSignIn(st.KeepReady);   // points at whichever copy is running
        if (Resident) { w.WatchPhones(st.OpenPhone && st.KeepReady); if (string.Equals(Environment.ProcessPath, Setup.Exe, StringComparison.OrdinalIgnoreCase)) try { PhoneAutoPlay.Set(st.OpenPhone && st.KeepReady); } catch { } }
        if (!test || Environment.GetEnvironmentVariable("DESK_UPDATE_BASE") != null) Updater.Start();   // a snapshot run never asks GitHub
    }

    private static FileSystemWatcher? _themeWatch;
    /// DeskBar (or another DeskDrawer window) picked a new theme for the suite: switch every window live.
    private void WatchSharedTheme()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(SharedTheme.File)!; Directory.CreateDirectory(dir);
            _themeWatch = new FileSystemWatcher(dir, "theme*.txt") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size, EnableRaisingEvents = true };
            void Changed() => Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(150);   // the writer may still hold the file
                if (SharedTheme.Read() is not { } id || id == Theme.FullId) return;
                Theme.Load(id); Theme.Apply(); foreach (var w in Windows.OfType<MainWindow>()) w.ThemeChangedElsewhere(id);
            });
            _themeWatch.Changed += (_, _) => Changed(); _themeWatch.Created += (_, _) => Changed(); _themeWatch.Renamed += (_, _) => Changed(); _themeWatch.Deleted += (_, _) => Changed();   // "Same colour for every app" back on removes the per-app files
        }
        catch { }
    }
}
