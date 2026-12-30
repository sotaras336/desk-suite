using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskDrawer;

/// The one window of a file job, in DeskDrawer's look: a question (replace? delete for good?), then progress, then what could not be done.
/// One per job, never modal: several copies each have their own, and closing one always means the safe answer (stop, skip).
internal sealed class JobWindow : Window
{
    private static int _open;
    private readonly IntPtr _near;
    private readonly TextBlock _caption = Text(11, "FgDim", FontWeights.SemiBold), _title = Text(17, "Fg", FontWeights.SemiBold);
    private readonly ContentControl _body = new() { Focusable = false, Margin = new Thickness(0, 12, 0, 0) };
    private readonly CheckBox _all = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private Action? _closed;          // what closing the window means right now
    private bool _done;
    internal bool Shut;               // closed, by you or by the job's end: never shown again
    private DispatcherTimer? _tick;
    internal readonly List<Button> Buttons = new();   // the self-test presses them
    internal string Heading => _title.Text;

    internal JobWindow(IntPtr near, string caption)
    {
        _near = near;
        Title = caption; Width = 470 * A11y.TextScale; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.CanMinimize; WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(BackgroundProperty, "MenuBg"); FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); UseLayoutRounding = true;
        SourceInitialized += (_, _) => { int dark = Theme.IsLight ? 0 : 1; Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); };
        Loaded += (_, _) => Place();   // before the first frame: it never jumps
        _all.SetResourceReference(ForegroundProperty, "Fg");
        _caption.Text = caption.ToUpperInvariant(); _title.TextWrapping = TextWrapping.Wrap; _title.MaxHeight = 70; _title.Margin = new Thickness(0, 2, 0, 0);
        _all.Margin = new Thickness(0, 0, 0, 14);   // on its own line: beside four buttons it was cut to "Do"
        var foot = new StackPanel { Margin = new Thickness(0, 18, 0, 0) }; foot.Children.Add(_all); foot.Children.Add(_buttons);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(_caption); root.Children.Add(_title); root.Children.Add(_body); root.Children.Add(foot); Content = root;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closing += (_, e) => { if (_done) return; if (_tick != null) e.Cancel = true; /* progress stays until the engine has stopped */ var c = _closed; _closed = null; c?.Invoke(); };
        _open++; Closed += (_, _) => { _open--; Shut = true; };
    }

    /// A question with its own buttons. Answers with the button's index; closing the window or Esc answers `escape`. `all` = the "do the same for the others" box.
    internal Task<(int Button, bool All)> Ask(string title, UIElement? body, string[] labels, int def, int escape, string? all = null)
    {
        var tcs = new TaskCompletionSource<(int, bool)>();
        StopProgress(); _title.Text = title; _body.Content = body; _body.Visibility = body == null ? Visibility.Collapsed : Visibility.Visible;
        _all.Visibility = all == null ? Visibility.Collapsed : Visibility.Visible; _all.Content = all; _all.IsChecked = false;
        void Answer(int i) { _closed = null; _buttons.IsEnabled = false; tcs.TrySetResult((i, _all.IsChecked == true)); }
        Fill(labels, def, Answer); _closed = () => tcs.TrySetResult((escape, false));
        if (IsVisible) Buttons[def].Focus();
        else { RoutedEventHandler? first = null; first = (_, _) => { Loaded -= first; Buttons[def].Focus(); }; Loaded += first; ShowActivated = true; Show(); Activate(); }
        return tcs.Task;
    }

    /// Something long that can't be stopped half-way (emptying the bin): what it is doing, no buttons.
    internal void Busy(string title)
    {
        StopProgress(); _title.Text = title; _body.Visibility = _all.Visibility = Visibility.Collapsed; _buttons.Children.Clear(); Buttons.Clear(); _closed = null;
        if (!IsVisible) { ShowActivated = OurWindowInFront(); Show(); }
    }

    /// A question the caller waits for, holding its window: which button (0 also for Esc and the close box).
    internal static int AskModal(Window owner, string caption, string title, string? text, string[] labels, int def)
    {
        var w = new JobWindow(new WindowInteropHelper(owner).Handle, caption) { ShowInTaskbar = false };
        if (owner.IsVisible) w.Owner = owner;
        int chosen = 0; w._title.Text = title; w._body.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        if (text != null) w._body.Content = Body(text);
        w.Fill(labels, def, i => { chosen = i; w._done = true; w.Close(); });
        w.Loaded += (_, _) => w.Buttons[def].Focus();
        w.ShowDialog(); return chosen;
    }

    /// DeskDrawer's warning window: says it and waits for nothing.
    internal static void Warn(Window? owner, string text)
    {
        var w = new JobWindow(owner == null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle, "DeskDrawer");
        w.Ask("That didn't work", Body(text), new[] { "OK" }, 0, 0).ContinueWith(_ => w.Dispatcher.BeginInvoke(w.Finish));
    }

    internal static TextBlock Body(string text) { var t = Text(13, "Fg"); t.Text = text; t.TextWrapping = TextWrapping.Wrap; return t; }

    /// Ends the question's buttons and follows the job: what it is doing, how far, how fast, and Cancel.
    internal void Progress(FileJob job)
    {
        var bar = new Grid { Height = 6, Margin = new Thickness(0, 10, 0, 8) };
        var back = new Border { CornerRadius = new CornerRadius(3) }; back.SetResourceReference(Border.BackgroundProperty, "Card");
        var fill = new Border { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 }; fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        StopProgress();   // a second round (the too-big ones, then the rest) must not leave the first timer running
        bar.Children.Add(back); bar.Children.Add(fill);
        var now = Text(13, "FgDim"); var stats = Text(12, "FgDim"); now.TextTrimming = stats.TextTrimming = TextTrimming.CharacterEllipsis;
        var panel = new StackPanel(); panel.Children.Add(now); panel.Children.Add(bar); panel.Children.Add(stats);
        _title.Text = job.Heading; _body.Content = panel; _body.Visibility = Visibility.Visible; _all.Visibility = Visibility.Collapsed;
        Fill(new[] { "Cancel" }, -1, _ => Close());
        _closed = () => { job.CancelAsked = true; now.Text = "Stopping…"; _buttons.IsEnabled = false; };
        var rate = new Queue<(long At, long Bytes)>();
        void Update()
        {
            long bytes = job.Bytes, total = job.BytesTotal, pt = job.PointsTotal, t = Environment.TickCount64;
            double part = pt > 0 ? Math.Clamp((double)job.Points / pt, 0, 1) : 0;
            fill.Width = bar.ActualWidth * part;
            if (!job.CancelAsked) now.Text = job.Current;
            var say = new List<string> { $"{part * 100:0}%" };
            if (total > 1 << 20 && bytes > 0)
            {
                say.Add($"{FileEntry.FormatSize(bytes)} of {FileEntry.FormatSize(total)}");
                rate.Enqueue((t, bytes)); while (rate.Count > 1 && t - rate.Peek().At > 4000) rate.Dequeue();
                var (at, was) = rate.Peek();
                if (t - at > 800 && bytes > was)
                {
                    double perSec = (bytes - was) * 1000.0 / (t - at);
                    say.Add($"{FileEntry.FormatSize((long)perSec)}/s"); say.Add(TimeLeft((total - bytes) / perSec));
                }
            }
            else if (job.ItemsTotal > 1) say.Add($"{job.Items:N0} of {job.ItemsTotal:N0} items");
            stats.Text = string.Join("  ·  ", say);
        }
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Update(), Dispatcher);
        if (!IsVisible) { ShowActivated = OurWindowInFront(); Show(); }   // never takes the keyboard from another program
        Update();
    }

    internal static string TimeLeft(double seconds) =>
        seconds < 5 ? "Almost done" : seconds < 90 ? $"About {Math.Ceiling(seconds / 5) * 5:0} seconds left" : seconds < 5400 ? $"About {Math.Round(seconds / 60):0} minutes left" : $"About {seconds / 3600:0.0} hours left";

    private void StopProgress() { _tick?.Stop(); _tick = null; _buttons.IsEnabled = true; }

    /// The job is over: the window goes.
    internal void Finish() { StopProgress(); _done = true; _closed = null; if (IsVisible) Close(); }

    private void Fill(string[] labels, int def, Action<int> chosen)
    {
        _buttons.Children.Clear(); Buttons.Clear(); _buttons.IsEnabled = true;
        for (int i = 0; i < labels.Length; i++)
        {
            int k = i;
            var b = new Button { Content = labels[i], MinWidth = 84, Height = 34, Margin = new Thickness(8, 0, 0, 0), Focusable = true, Template = i == def ? Primary : Plain };
            b.SetResourceReference(ForegroundProperty, i == def ? "OnAccent" : "Fg");
            b.Click += (_, _) => chosen(k);
            _buttons.Children.Add(b); Buttons.Add(b);
        }
    }

    private static ControlTemplate MakeTemplate(string background) => (ControlTemplate)XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
        "<Border x:Name='Ring' CornerRadius='8' BorderThickness='2' BorderBrush='Transparent'><Border x:Name='Bd' CornerRadius='6' Padding='12,0' Background='{DynamicResource " + background + "}'>" +
        "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border></Border><ControlTemplate.Triggers>" +
        "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.85'/></Trigger>" +
        "<Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Ring' Property='BorderBrush' Value='{DynamicResource FgDim}'/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate>");
    private static ControlTemplate? _primary, _plain;
    private static ControlTemplate Primary => _primary ??= MakeTemplate("Accent");
    private static ControlTemplate Plain => _plain ??= MakeTemplate("CardHover");

    internal static TextBlock Text(double size, string brush, FontWeight? weight = null)
    {
        var t = new TextBlock { FontSize = size, FontWeight = weight ?? FontWeights.Normal };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush); return t;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int L, T, R, B; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Box r);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);

    private static bool OurWindowInFront() { GetWindowThreadProcessId(GetForegroundWindow(), out int pid); return pid == Environment.ProcessId; }

    /// Over the middle of the window the job was started from (screen centre when that one is gone); each further job a step lower.
    private void Place()
    {
        var me = new WindowInteropHelper(this).Handle; if (!GetWindowRect(me, out var mine)) return;
        int w = mine.R - mine.L, h = mine.B - mine.T, step = (_open - 1) % 6 * 32;
        var near = _near == IntPtr.Zero && OurWindowInFront() && GetForegroundWindow() != me ? GetForegroundWindow() : _near;
        if (near != IntPtr.Zero && IsWindowVisible(near) && !IsIconic(near) && GetWindowRect(near, out var o))
        {
            SetWindowPos(me, IntPtr.Zero, (o.L + o.R - w) / 2 + step, (o.T + o.B - h) / 2 + step, 0, 0, 0x15 /* NOSIZE | NOZORDER | NOACTIVATE */);
            var front = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x != this && new WindowInteropHelper(x).Handle == near);
            if (front is { Topmost: true }) Topmost = true;
        }
        else { var a = SystemParameters.WorkArea; Left = a.Left + (a.Width - ActualWidth) / 2 + step; Top = a.Top + (a.Height - ActualHeight) / 2 + step; }
    }
}
