using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace DeskDrawer;

/// Apps that start explorer.exe with a folder themselves (CurseForge through Overwolf, many installers) never ask Windows how to open folders, so no registry entry reaches them.
/// The explorer.exe they start only passes the request on to Windows and quits. The kept-ready copy reads its command line, stops it before it passes anything on, and opens the folder
/// here: no File Explorer window is ever made. Explorer windows opened any other way are not touched, and whenever DeskDrawer cannot take the folder, Explorer is left to do it.
internal static class ExplorerCatch
{
    /// An antivirus could take "a program closing explorer.exe" for an attack. When it shows (the close is refused, DeskDrawer is killed right after one, or its program file
    /// disappears, which DeskBar reports), this is switched off and the person told; Settings turns it on again. Nothing here hides from an antivirus or works around it.
    internal static Func<IntPtr, bool> Close = process => TerminateProcess(process, 0);   // the self-test and --catchtest stand in for an antivirus
    /// --catchtest --refuse: says the close was refused, then closes a moment later so that no window shows on screen.
    internal static void StandInRefusal() => Close = process =>
    {
        var launcher = System.Diagnostics.Process.GetProcessById((int)GetProcessId(process));
        System.Threading.Tasks.Task.Delay(30).ContinueWith(_ => { try { launcher.Kill(); } catch { } });
        return false;
    };
    private static string Note => Path.Combine(Settings.Folder, "explorer-takeover.txt");    // "pending" for a few seconds after each takeover, then "done"
    private static string Removed => Path.Combine(Settings.Folder, "explorer-catch-off.txt");   // left by DeskBar (deskapps.cpp)
    private static readonly System.Threading.Timer Later = new(_ => Settle());
    private static bool _pending;
    private static int _refused;
    private static uint _handled;   // one launcher makes that window twice: take it on once, or one refusal would count as two

    private static void Write(string what) { _pending = what == "pending"; try { File.WriteAllText(Note, what); } catch { } }

    /// The takeover is behind us and we are still here (also called on a clean quit and at sign-out).
    internal static void Settle() { if (_pending) Write("done"); }

    /// Why it must be off now, from how things ended last time; null: nothing happened. Asked once, at start.
    internal static string? LastTimeReason()
    {
        try
        {
            if (File.Exists(Removed)) { File.Delete(Removed); return "DeskDrawer's program file was removed just after it took over a folder, which an antivirus can do."; }
            var note = new FileInfo(Note);
            // only since this start of Windows: a shutdown in those few seconds is no antivirus
            if (!note.Exists || note.LastWriteTimeUtc < DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64) || File.ReadAllText(Note) != "pending") return null;
            Write("done");
            return "DeskDrawer was closed just after it took over a folder, which an antivirus can do.";
        }
        catch { return null; }
    }

    /// wanted: is it switched on; open and switchOff (given the reason) run on ui. A thread of its own, so a busy window thread cannot make it late.
    public static void Start(Dispatcher ui, Func<bool> wanted, Action<List<string>> open, Action<string> switchOff)
    {
        if (LastTimeReason() is { } why) ui.BeginInvoke(() => switchOff(why));
        new Thread(() =>
        {
            WinEvent seen = (_, _, hwnd, obj, child, _, _) => { try { if (obj == 0 && child == 0) Look(hwnd, ui, wanted, open, switchOff); } catch { } };   // any failure: Explorer opens, as it would without us
            SetWinEventHook(0x8000 /*EVENT_OBJECT_CREATE*/, 0x8000, IntPtr.Zero, seen, 0, 0, 0 /*WINEVENT_OUTOFCONTEXT*/);
            Dispatcher.Run();
            GC.KeepAlive(seen);
        }) { IsBackground = true, Name = "DeskDrawer explorer catch", Priority = ThreadPriority.Highest }.Start();   // the launcher lives a fraction of a second, also on a busy PC
    }

    private static void Look(IntPtr hwnd, Dispatcher ui, Func<bool> wanted, Action<List<string>> open, Action<string> switchOff)
    {
        var cls = new StringBuilder(32); GetClassName(hwnd, cls, cls.Capacity);
        if (cls.ToString() != "OleMainThreadWndClass") return;   // made as explorer.exe starts COM, just before it passes the request on
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _handled) return;
        var process = OpenProcess(0x1001 /*query limited + terminate*/, false, pid);
        if (process == IntPtr.Zero) return;   // run as administrator: not ours to stop, so not ours to open either
        try
        {
            var name = new StringBuilder(520); int length = name.Capacity;
            if (!QueryFullProcessImageName(process, 0, name, ref length) || !IsExplorer(name.ToString())) return;
            if (Target(CommandLine(process)) is not { } target || !wanted() || !(Reach.Dir(target) || Reach.File(target))) return;
            ui.Invoke(() => { }, DispatcherPriority.Input, default, TimeSpan.FromMilliseconds(500));   // a stuck window: throws, and Explorer opens instead
            // shortcut: if explorer.exe ever passes the request on before this (only on a badly stalled PC), Explorer opens it as before
            _handled = pid;
            Write("pending");   // before the close: an antivirus may act right on it
            if (!Close(process))
            {
                Write("done");
                // still running: refused (not just gone already). Twice in a row, so one odd moment does not switch it off
                if (!GetExitCodeProcess(process, out uint code) || code != 259 /*STILL_ACTIVE*/ || ++_refused < 2) return;
                _refused = 0;
                ui.BeginInvoke(() => switchOff("Something stopped DeskDrawer from closing File Explorer's helper, usually an antivirus."));
                return;
            }
            _refused = 0; Later.Change(5000, Timeout.Infinite);
            var nothing = new INPUT(); SendInput(1, ref nothing, Marshal.SizeOf<INPUT>());   // an empty mouse input: lets our window come in front of the app that asked
            ui.BeginInvoke(() => open(new List<string> { target }));
        }
        finally { CloseHandle(process); }
    }

    private static bool IsExplorer(string exe)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return string.Equals(exe, Path.Combine(windows, "explorer.exe"), StringComparison.OrdinalIgnoreCase)
            || string.Equals(exe, Path.Combine(windows, "SysWOW64", "explorer.exe"), StringComparison.OrdinalIgnoreCase);   // what 32-bit apps start
    }

    /// The folder or file an "explorer.exe ..." command line asks for. Null for anything else (no argument, shell: places, ::{...}, /factory, /root): those stay File Explorer's.
    internal static string? Target(string commandLine)
    {
        var s = commandLine.Trim();
        int i = s.StartsWith('"') ? s.IndexOf('"', 1) + 1 : s.IndexOf(' ');
        if (i <= 0 || i >= s.Length) return null;
        s = s[i..].Trim();
        while (s.StartsWith('/'))
        {
            int comma = s.IndexOf(',');
            if (comma < 0 || s[..comma].Trim().ToLowerInvariant() is not ("/select" or "/e" or "/n")) return null;
            s = s[(comma + 1)..].Trim();
        }
        s = App.CleanPath(s.Replace("\"", "").Trim().Replace('/', '\\'));
        return Path.IsPathFullyQualified(s) ? s : null;
    }

    private static string CommandLine(IntPtr process)
    {
        var buffer = Marshal.AllocHGlobal(0x10100);
        try
        {
            if (NtQueryInformationProcess(process, 60 /*ProcessCommandLineInformation*/, buffer, 0x10100, out _) != 0) return "";
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);   // a UNICODE_STRING
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private delegate void WinEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public int Type; public int X, Y, Data, Flags, Time; public IntPtr Extra; }
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEvent callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref INPUT input, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, int code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr process, int what, IntPtr buffer, int size, out int needed);
}
