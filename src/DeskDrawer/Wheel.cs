using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Diagnostics;

namespace DeskDrawer;

/// WPF's ScrollViewer moves a whole notch (3 lines) for every wheel message, whatever its size. A precision touchpad sends dozens of tiny ones per swipe,
/// so a short swipe flew across the folder. This scrolls by the message's own delta (120 = one notch = Windows' "lines per notch"), times Settings > Speed > Scrolling.
static class Wheel
{
    public static double Speed = 1;
    public static double Px(int delta) { int lines = SystemParameters.WheelScrollLines; return delta / 120.0 * 16 * (lines is > 0 and <= 20 ? lines : 3) * Speed; }

    /// A wheel notch used to move the list a whole step at once (a jump), and a touchpad's dozens of tiny messages each jumped on their own. Now every message only
    /// moves the TARGET; the list glides toward it a frame at a time (about 45 ms to cover most of the way), so it follows the finger and stops softly.
    sealed class Glide { public double Target, Cur, Last; public bool Running; }
    static readonly ConditionalWeakTable<ScrollViewer, Glide> Glides = new();

    public static void Scroll(ScrollViewer sv, int delta)
    {
        if (sv.ScrollableHeight <= 0) return;
        var g = Glides.GetValue(sv, _ => new Glide());
        if (!g.Running) { g.Cur = g.Target = g.Last = sv.VerticalOffset; }
        g.Target = Math.Clamp(g.Target - Px(delta), 0, sv.ScrollableHeight);
        if (g.Running) return;
        g.Running = true; long t0 = Stopwatch.GetTimestamp(); EventHandler? tick = null;
        tick = (_, _) =>
        {
            long now = Stopwatch.GetTimestamp(); double dt = Math.Min(0.05, (now - t0) / (double)Stopwatch.Frequency); t0 = now;
            // the scrollbar was dragged, a key moved it, the list was reloaded or hidden: it is not ours any more
            if (!sv.IsVisible || sv.ScrollableHeight <= 0 || Math.Abs(sv.VerticalOffset - g.Last) > 2) { g.Running = false; CompositionTarget.Rendering -= tick; return; }
            g.Target = Math.Clamp(g.Target, 0, sv.ScrollableHeight);
            g.Cur += (g.Target - g.Cur) * (1 - Math.Exp(-dt * 22));
            if (Math.Abs(g.Target - g.Cur) < 0.4) g.Cur = g.Target;
            sv.ScrollToVerticalOffset(g.Cur); g.Last = g.Cur;
            if (g.Cur == g.Target) { g.Running = false; CompositionTarget.Rendering -= tick; }
        };
        CompositionTarget.Rendering += tick;
    }

    public static void Attach(ScrollViewer sv) => sv.PreviewMouseWheel += (_, e) => { if (e.Handled || sv.ScrollableHeight <= 0) return; Scroll(sv, e.Delta); e.Handled = true; };
}
