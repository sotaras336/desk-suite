using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// --pickenter report.txt: Save picker open in a temp folder; Enter pressed on the element that has the keyboard focus after each way of getting there (in-process key events, no desktop input).
    public static int PickEnter(string reportFile)
    {
        var sb = new StringBuilder(); int fail = 0;
        string root = Path.Combine(Path.GetTempPath(), "dd-enter-" + Environment.ProcessId); Directory.CreateDirectory(Path.Combine(root, "sub"));
        void Pump(int ms) { var fr = new System.Windows.Threading.DispatcherFrame(); var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) }; t.Tick += (_, _) => { t.Stop(); fr.Continue = false; }; t.Start(); System.Windows.Threading.Dispatcher.PushFrame(fr); }
        void Enter(UIElement el)
        {
            var src = PresentationSource.FromVisual(el);
            var pre = new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent }; el.RaiseEvent(pre);
            if (!pre.Handled) el.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        }
        string? expect = null;
        string Run(string name, Func<MainWindow, UIElement> focusIt)
        {
            var w = MainWindow.ForPick(root, "report.txt", "Save", new[] { "Text (*.txt)" }, 0, "Save As", 0, 0, 800, 600);
            w.Show(); Pump(1500);
            var el = focusIt(w); Pump(200); Enter(el); Pump(600);
            string got = w.Result is { Count: > 0 } r ? r[0] : "(nothing: picker still waiting)";
            bool ok = got == Path.Combine(expect ?? root, "report.txt");
            sb.AppendLine((ok ? "PASS " : "FAIL ") + name + "  -> " + got); if (!ok) fail++;
            w.FinishPick(); return got;
        }
        try
        {
            Run("control: Enter in the file-name box saves in the open folder", w => w.PickName);
            Run("Enter with the focus on the Save button area / nowhere in particular (the window itself)", w => w);
            Run("Enter in the file list with no row selected (clicked the empty space)", w => w.List);
            Run("Enter after the folder tree had the focus (clicking a real folder under Quick access)", w =>
            {
                TreeViewItem? Find(ItemsControl c, int d) { foreach (var o in c.Items) if (o is TreeViewItem t) { if (t.Tag is string p && Directory.Exists(p) && p.Contains("Downloads", StringComparison.OrdinalIgnoreCase)) return t; if (d > 0 && Find(t, d - 1) is { } f) return f; } return null; }
                var ti = Find(w.Tree, 3) ?? throw new Exception("no Downloads item in the tree"); expect = (string)ti.Tag; ti.IsSelected = true; ti.Focus(); return ti;
            });
            expect = null;
        }
        catch (Exception ex) { sb.AppendLine("FAIL exception " + ex); fail++; }
        finally { try { Directory.Delete(root, true); } catch { } }
        sb.AppendLine($"{fail} failure(s)"); File.WriteAllText(reportFile, sb.ToString()); return fail;
    }
}
