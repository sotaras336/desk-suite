namespace DeskDrawer;

/// File jobs under way in this process (copy, move, delete, zip, a phone save). Nothing that would end the process may cut one off.
internal static class Jobs
{
    private static int _n;
    private static EventWaitHandle? _mark;   // exists while busy, so Setup (another process) can see it
    private static readonly List<Action> _waiting = new();
    private static string Mark(int pid) => "DeskDrawer-busy-" + pid;

    public static bool Busy { get { lock (_waiting) return _n > 0; } }

    public static bool IsBusy(int pid) { if (!EventWaitHandle.TryOpenExisting(Mark(pid), out var h)) return false; h.Dispose(); return true; }

    public static IDisposable Start()
    {
        lock (_waiting) if (_n++ == 0) _mark = new EventWaitHandle(false, EventResetMode.ManualReset, Mark(Environment.ProcessId));
        return new End();
    }

    /// Runs on the window thread once nothing is left (straight away when nothing is running).
    public static void WhenIdle(Action then)
    {
        lock (_waiting) if (_n > 0) { _waiting.Add(then); return; }
        System.Windows.Application.Current.Dispatcher.BeginInvoke(then);
    }

    private sealed class End : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            List<Action> run;
            lock (_waiting)
            {
                if (_done) return; _done = true;
                if (--_n > 0) return;
                _mark?.Dispose(); _mark = null; run = _waiting.ToList(); _waiting.Clear();
            }
            foreach (var a in run) System.Windows.Application.Current?.Dispatcher.BeginInvoke(a);
        }
    }
}
