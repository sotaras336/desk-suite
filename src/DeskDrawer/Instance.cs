using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Windows;

namespace DeskDrawer;

/// One DeskDrawer window: opening a folder (double-click on the desktop, Win+E, a shortcut) while DeskDrawer is already open sends the folder to it
/// as a new tab instead of starting a second window. Ctrl+N passes --new-window to get a real second window.
public static class Instance
{
    internal static string PipeName = "DeskDrawer-" + Environment.UserName + "-" + System.Diagnostics.Process.GetCurrentProcess().SessionId;

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);

    /// Quick check without connecting: is someone listening on our pipe? Listing the pipe folder doesn't open the pipe: File.Exists() would, and use up the one waiting connection.
    public static bool IsRunning() => System.IO.Directory.EnumerateFileSystemEntries(@"\\.\pipe\").Any(n => n.EndsWith(PipeName, StringComparison.Ordinal));

    /// True if a running DeskDrawer took the folders (this process should then quit).
    public static bool HandOff(IReadOnlyList<string> paths)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            if (!IsRunning()) return false;
            pipe.Connect(250);
            AllowSetForegroundWindow(-1);   // ASFW_ANY: let the running window come to the front
            using var w = new StreamWriter(pipe); w.Write(string.Join("\n", paths)); w.Flush();
            return true;
        }
        catch { return false; }   // nobody listening: we are the first one
    }

    /// A later launch waits this long for the claiming copy to have its window, then opens its own (20 s: a window took up to 12 s on a busy PC, so a shorter wait gave up on copies that were fine). A folder request older than StaleMs is then
    /// dropped: the launch that sent it has given up, and opening it too would show it twice.
    internal const int SenderWaitMs = 20_000, StaleMs = 21_000;

    private static Mutex? _claim;                    // held until the process ends, however it ends
    private static EventWaitHandle? _ready;          // set once this copy's window can take requests
    private static Action<List<string>>? _receive;
    private static readonly List<(List<string> Paths, long At)> _waiting = new();
    private static bool _listening;
    private static volatile bool _closing;
    private static Thread? _listener;

    /// How long a running copy has to pick a request up before the sender takes it for stuck and opens its own window.
    internal const int AnswerMs = 5000;
    private static EventWaitHandle AnsweredEvent() => new(false, EventResetMode.ManualReset, ClaimName + "-answered");

    /// Quitting: stop taking requests and give up the claim, so the next start does not hand its folder to a copy on its way out.
    public static void Release()
    {
        if (_listening && !_closing) { _closing = true; HandOff(Array.Empty<string>()); _listener?.Join(1000); }   // the empty request wakes the waiting pipe
        _claim?.Dispose(); _claim = null;
    }

    private static string ClaimName => @"Local\" + PipeName;
    private static EventWaitHandle ReadyEvent() => new(false, EventResetMode.ManualReset, ClaimName + "-ready");

    /// "I am the copy that stays ready", taken before anything loads. The pipe alone could not say that: it opened only after the window was built,
    /// and at a slow sign-in the second sign-in start came first, so two copies stayed (24 Dec: 99 s apart).
    public static bool Claim()
    {
        try { var m = new Mutex(false, ClaimName, out bool first); if (!first) { m.Dispose(); return false; } _claim = m; }
        catch { return false; }   // held by a copy running as administrator
        _ready = ReadyEvent(); _ready.Reset();
        return true;
    }

    /// Ends this process unless its window is up in time: a start that hangs must not keep the claim.
    public static void GiveUpUnlessReady(TimeSpan time)
    {
        if (_ready is not { } ready) return;
        new Thread(() => { if (!ready.WaitOne(time)) System.Diagnostics.Process.GetCurrentProcess().Kill(); }) { IsBackground = true }.Start();
    }

    /// Another copy holds the claim: give it the folders and wait for it to have its window. False (it is stuck or gone): open a window of our own.
    public static bool HandOffAndWait(IReadOnlyList<string> paths, int waitMs = SenderWaitMs)
    {
        using var answered = AnsweredEvent(); answered.Reset();
        for (long until = Environment.TickCount64 + 2000; !HandOff(paths); Thread.Sleep(50))   // claimed a moment ago: its pipe comes right after
            if (Environment.TickCount64 > until) return false;
        if (!Mutex.TryOpenExisting(ClaimName, out var claim)) return true;   // a copy without a claim: listening means it has its window
        claim.Dispose();
        using var ready = ReadyEvent(); return ready.WaitOne(waitMs) && answered.WaitOne(AnswerMs);
    }

    /// Settings changes and --quit always count; a folder or "come to the front" request only while its sender still waits.
    internal static bool Wanted(List<string> paths, long ageMs) => ageMs < StaleMs || paths.Count > 0 && paths[0].StartsWith("--");

    /// The kept-ready copy listens for folders sent by later launches. receive runs on the UI thread with the paths (empty = just come to the front).
    /// Program calls it with no receive, before anything loads: what arrives then waits, and is delivered when the window calls it again.
    public static void Listen(Action<List<string>>? receive = null)
    {
        if (receive != null)
            lock (_waiting)
            {
                _receive = receive;
                foreach (var (paths, at) in _waiting) if (Wanted(paths, Environment.TickCount64 - at)) Deliver(paths);
                _waiting.Clear(); _ready?.Set();
            }
        if (_listening) return;
        _listening = true;
        NamedPipeServerStream Server() => new(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
        NamedPipeServerStream? made = null; try { made = Server(); } catch { }   // made here, so the pipe exists when this returns
        _listener = new Thread(() =>
        {
            for (var next = made; !_closing; next = null)
            {
                try
                {
                    using var server = next ?? Server();
                    server.WaitForConnection();
                    using var r = new StreamReader(server); var text = r.ReadToEnd();
                    if (_closing) return;
                    Arrived(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList());
                }
                catch { Thread.Sleep(500); }
            }
        }) { IsBackground = true, Name = "DeskDrawer instance" };
        _listener.Start();
    }

    private static void Arrived(List<string> paths)
    {
        lock (_waiting)
        {
            if (_receive != null) { Deliver(paths); return; }
            _waiting.Add((paths, Environment.TickCount64));
        }
        if (paths is ["--quit"]) GiveUpUnlessReady(TimeSpan.FromSeconds(10));   // asked to close while still loading: an install waits 20 s for us
    }

    private static void Deliver(List<string> paths)
    {
        var receive = _receive!; long posted = Environment.TickCount64;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!(paths.Count > 0 && paths[0].StartsWith("--")) && Environment.TickCount64 - posted >= AnswerMs) return;   // its sender gave up and opened its own window
            using (var answered = AnsweredEvent()) answered.Set();
            receive(paths);
        });
    }
}
