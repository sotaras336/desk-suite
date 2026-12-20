using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// A dialog that asks for a folder with a button that doesn't say "Folder" ("Upload") is still a folder picker.
    internal static void PickFolderMode(Action<string, bool, string> check)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var up = MainWindow.ForPick(docs, "", "Upload", Array.Empty<string>(), -1, "Upload", 0, 0, 800, 600, isFolder: true);
        check("folder picker: recognised from the dialog's structure, whatever its button says", up.PickIsFolder, "");
        up.FinishPick();
        var op = MainWindow.ForPick(docs, "", "Open", Array.Empty<string>(), -1, "Open", 0, 0, 800, 600);
        check("folder picker: an ordinary Open is not taken for one", !op.PickIsFolder, "");
        op.FinishPick();
    }

    /// A hung app's see-through change must not hold up another app's dialog: B's dialog is made see-through and back while A (another app) is hung for 3 s.
    internal static void DialogStyler(Action<string, bool, string> check)
    {
        (IntPtr h, Dispatcher d, Window w) Spawn(string title)
        {
            IntPtr h = IntPtr.Zero; Dispatcher? d = null; Window? w = null; var ready = new ManualResetEventSlim();
            var th = new Thread(() => { w = new Window { Width = 500, Height = 300, Left = -3000, Top = -3000, ShowActivated = false, ShowInTaskbar = false, Title = title, WindowStyle = WindowStyle.None }; w.Show(); h = new WindowInteropHelper(w).Handle; d = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); });
            th.SetApartmentState(ApartmentState.STA); th.IsBackground = true; th.Start(); ready.Wait(15000); return (h, d!, w!);
        }
        var a = Spawn("styler A"); var b = Spawn("styler B");
        try
        {
            a.d.BeginInvoke(() => Thread.Sleep(3000)); Thread.Sleep(150);
            DialogSwitch.TestFade(a.h);            // queued: waits for app A
            DialogSwitch.TestFade(b.h); DialogSwitch.TestReveal(b.h);   // B: see-through, then back
            var sw = System.Diagnostics.Stopwatch.StartNew(); bool done = DialogSwitch.TestStylesDone(b.h, 1500);   // B's queued changes have all been made
            check("dialog styles: a hung app's dialog doesn't hold up another app's dialog", done && !Layered(b.h), $"(B's changes done: {done} after {sw.ElapsedMilliseconds} ms; before the fix they waited for A's 3 s hang)");
            a.d.Invoke(() => { }); DialogSwitch.TestStylesDone(a.h, 5000);
            // the picker's own (UI) thread must not wait for a hung app either: writing the log line about its dialog, and reading its folder, run off that thread
            a.d.BeginInvoke(() => Thread.Sleep(3000)); Thread.Sleep(150);
            sw.Restart(); DialogSwitch.TestMiss(a.h); long miss = sw.ElapsedMilliseconds;
            check("dialog log: noting a hung app's dialog doesn't make the picker wait for it", miss < 150, $"({miss} ms)");
        }
        finally { try { a.d.InvokeShutdown(); b.d.InvokeShutdown(); } catch { } DialogSwitch.TestForget(a.h); DialogSwitch.TestForget(b.h); }
    }
}
