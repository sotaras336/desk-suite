namespace DeskDrawer;

/// Our own entry point, so opening a folder while DeskDrawer is already running just sends it over and exits
/// before WPF (about 0.5 s of loading) even starts.
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--dialog-guard") return DialogGuard.Run(args);   // first, before anything loads: see DialogGuard
        if (args.Contains("--uninstall")) return Setup.Uninstall();
        if (args.Contains("--quit")) { Instance.HandOff(new[] { "--quit" }); return 0; }   // from a command line it used to only bring the running window up
        if (Setup.IsSetupName() || args.Contains("--install")) return Setup.Install(start: !args.Contains("--nostart"));   // "DeskDrawer-Setup.exe" from the website: install, then start the installed copy (--nostart: Desk-Setup.exe installs several apps and starts none of them itself)
        // --set (the Desk settings window, when DeskDrawer's pipe was busy): App handles it; it used to be handed over here as a folder called "KeepReady=1"
        bool plain = args.Any(a => a is "--selftest" or "--phonetest" or "--makeicon" or "--shortcuts" or "--snapshot" or "--dialogtest" or "--picktest" or "--pickenter" or "--pickshot" or "--settingsshot" or "--default" or "--background" or "--uitest" or "--set" or "--catchtest");   // a test run never hands its arguments to the copy you are using
        bool background = args.Contains("--background");
        if (!args.Contains("--new-window") && (background || !plain))   // a start that would become the copy kept ready
        {
            if (background && !Settings.Load().KeepReady) return 0;
            NormalPriority();
            if (!Instance.IsRunning() && Instance.Claim()) { Instance.Listen(); Instance.GiveUpUnlessReady(TimeSpan.FromMinutes(5)); }   // first thing: see Instance.Claim
            else if (background || Instance.HandOffAndWait(args.Where(a => !a.StartsWith("--")).Select(App.CleanPath).ToList())) return 0;
            else App.PlainWindow = true;   // the other copy did not get its window up: a plain window, not a second kept-ready copy
        }
        var app = new App(); app.InitializeComponent(); int code = app.Run();
        ExplorerCatch.Settle();
        Leave(code);
        return code;
    }

    /// Everything is saved and closed by now: end at once. The runtime's own shutdown waits for its clean-up thread, which a hung add-in blocks for good
    /// (Google Drive's menu add-in, 28 Dec: the closed copy never ended, and every new start was handed to it, so nothing opened).
    internal static void Leave(int code) => TerminateProcess(System.Diagnostics.Process.GetCurrentProcess().Handle, code);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, int code);

    /// The sign-in task starts us "below normal" (Task Scheduler's default), with low disk and memory priority too: the copy kept ready waited
    /// behind any busy program, and its memory was the first Windows took back, so a folder asked for after a while opened slowly.
    internal static void NormalPriority()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        try { me.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal; } catch { }
        int io = 2 /*normal*/, memory = 5 /*normal*/;
        NtSetInformationProcess(me.Handle, 33 /*ProcessIoPriority*/, ref io, sizeof(int));
        SetProcessInformation(me.Handle, 0 /*ProcessMemoryPriority*/, ref memory, sizeof(int));
    }
    [System.Runtime.InteropServices.DllImport("ntdll.dll")] private static extern int NtSetInformationProcess(IntPtr process, int what, ref int value, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int what, ref int value, int size);
}
