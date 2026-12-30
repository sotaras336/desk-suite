using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskTune;

/// The one background look: DeskTune.exe --check, once per sign-in, only while "Tell me at sign-in" is on (off until you turn it on).
/// It shows one small note if there is something to tell, and otherwise nothing at all: no window, nothing on the bar.
public static class Watch
{
    public const string RunName = "DeskTune check";
    internal static string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// Each looks at the freshly built list and returns one line per thing to tell. New warnings go here: one watcher, one note.
    public static readonly List<Func<List<Tweak>, IEnumerable<string>>> Sources = new() { TurnedBackOn };

    /// The setting is the sign-in entry itself. The entry also serves the new-startup warning: "--new-only" when only that one is on.
    public static bool Enabled
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) is string c && !c.EndsWith(" --new-only"); }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value || NewStartup.Enabled) k.SetValue(RunName, $"\"{App.InstalledExe}\" --check" + (value ? "" : " --new-only"));
            else k.DeleteValue(RunName, false);
        }
    }

    static IEnumerable<string> TurnedBackOn(List<Tweak> tweaks)
    {
        var back = tweaks.Where(Log.Reverted).Select(t => t.Title).ToList();
        if (back.Count > 0) yield return Summary(back);
    }

    public static string Summary(IReadOnlyList<string> titles) =>
        "Turned back on since you switched " + (titles.Count == 1 ? "it" : "them") + " off: " + string.Join(", ", titles.Take(3).Select(t => $"\u201C{t}\u201D")) + (titles.Count > 3 ? $" and {titles.Count - 3} more" : "") + ".";

    /// What there is to say: the lines, and the apps that newly start with Windows. "now": DeskBar saw something appear; only those are news.
    public static (List<string> Lines, List<Tweak> Fresh, List<Tweak> All) Look(bool now, bool newOnly)
    {
        if (Log.TouchedApps) AppxOp.Scan();   // a couple of seconds of PowerShell: only when you have removed an app
        var tweaks = Catalogue.Build();
        if (!now) SignInCost.Record(tweaks);
        var lines = now || newOnly ? new List<string>() : Sources.SelectMany(s => s(tweaks)).ToList();
        var fresh = NewStartup.Enabled ? NewStartup.Find(tweaks, NewStartup.Read()) : new List<Tweak>();
        return (lines, fresh, tweaks);
    }

    internal static async void Run(bool now = false, bool newOnly = false)
    {
        try
        {
            using (var me = Process.GetCurrentProcess()) me.PriorityClass = ProcessPriorityClass.BelowNormal;
            await Task.Delay(now ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(2));   // sign-in finishes first, and apps that add themselves back have done it
            var one = new Mutex(false, "DeskTune.Check");   // one look at a time, so one app isn't told twice; freed when this process ends
            while (true) { try { if (one.WaitOne(0)) break; } catch (AbandonedMutexException) { break; } await Task.Delay(2000); }
            var (lines, fresh, all) = await Task.Run(() => Look(now, newOnly));
            bool Something() => lines.Count > 0 || fresh.Count > 0;
            for (int i = 0; Something() && !MayNotify() && i < 120; i++) await Task.Delay(TimeSpan.FromSeconds(30));   // a full-screen game or presentation is up
            if (!Something() || !MayNotify()) { Application.Current.Shutdown(); return; }   // not told: not remembered, so the next look finds it again
            SharedTheme.First(); Theme.Load(SharedTheme.Read()); Theme.Apply();
            var note = Note(lines, fresh); note.Closed += (_, _) => Application.Current.Shutdown(); note.Show();
            if (NewStartup.Enabled) NewStartup.Remember(all);
            one.ReleaseMutex();
        }
        catch { Application.Current.Shutdown(); }
    }

    /// The note in the bottom-right corner. Sized and placed before it is shown, so it appears whole; it doesn't take the keyboard.
    public static Window Note(IReadOnlyList<string> lines, IReadOnlyList<Tweak>? fresh = null)
    {
        const double width = 400;
        var w = new Window { Title = "DeskTune", Width = width, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true, UseLayoutRounding = true, Background = Theme.IsLight ? Brushes.White : Brushes.Black };
        TextBlock Text(string s, double size, string brush) { var t = new TextBlock { Text = s, FontSize = size, TextWrapping = TextWrapping.Wrap }; t.SetResourceReference(TextBlock.ForegroundProperty, brush); return t; }
        TapBorder Pill(string label, bool primary, Action click)
        {
            var t = Text(label, 14, primary ? "OnAccent" : "Fg"); t.VerticalAlignment = VerticalAlignment.Center;
            var b = new TapBorder { Child = t, MinHeight = 44, CornerRadius = new CornerRadius(22), Padding = new Thickness(20, 0, 20, 0), Margin = new Thickness(8, 0, 0, 0), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
            b.SetResourceReference(Border.BackgroundProperty, primary ? "Accent" : "Card"); b.SetResourceReference(Border.BorderBrushProperty, primary ? "Accent" : "CardLine");
            b.MouseLeftButtonUp += (_, _) => click(); A11y.Button(b, label, click);
            return b;
        }
        var body = new StackPanel();
        var title = Text("DeskTune", 16, "Fg"); title.FontWeight = FontWeights.SemiBold; body.Children.Add(title);
        foreach (var line in lines) { var t = Text(line, 13.5, "Fg"); t.Margin = new Thickness(0, 6, 0, 0); body.Children.Add(t); }
        foreach (var app in (fresh ?? Array.Empty<Tweak>()).Take(3))
        {
            bool locked = app.Admin && !Elevation.IsAdmin;
            var t = Text($"{NewStartup.Name(app)} now starts with Windows." + (locked ? " Switching it off needs administrator rights: open DeskTune." : ""), 13.5, "Fg"); t.VerticalAlignment = VerticalAlignment.Center;
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (!locked)
            {
                TapBorder? off = null;
                off = Pill("Turn it off", false, () =>
                {
                    off!.Visibility = Visibility.Collapsed;   // once
                    try { Log.Apply(app); t.Text = $"{NewStartup.Name(app)} won't start with Windows. DeskTune can undo this."; }
                    catch (Exception ex) { t.Text = $"Couldn't turn off {NewStartup.Name(app)} ({ex.Message})."; }
                });
                DockPanel.SetDock(off, Dock.Right); row.Children.Add(off);
            }
            row.Children.Add(t); body.Children.Add(row);
        }
        if (fresh?.Count > 3) { var more = Text($"And {fresh.Count - 3} more: open DeskTune.", 13.5, "Fg"); more.Margin = new Thickness(0, 10, 0, 0); body.Children.Add(more); }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(Pill("Not now", false, w.Close));
        buttons.Children.Add(Pill("Open DeskTune", true, () => { try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false }); } catch { } w.Close(); }));
        body.Children.Add(buttons);
        var root = new Border { Child = body, Padding = new Thickness(18, 14, 18, 16), BorderThickness = new Thickness(1) };
        root.SetResourceReference(Border.BackgroundProperty, "WinBg"); root.SetResourceReference(Border.BorderBrushProperty, "CardLine");
        w.Content = root;
        root.Measure(new Size(width, double.PositiveInfinity));
        var area = SystemParameters.WorkArea;
        double scale = A11y.TextScale;   // Windows' text size: A11y draws the content that much larger, so the window is too, or its buttons are cut off
        w.Width = width * scale; w.Height = Math.Ceiling(root.DesiredSize.Height * scale); w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = area.Right - w.Width - 12; w.Top = area.Bottom - w.Height - 12;
        w.SourceInitialized += (_, _) => { int round = 2; MainWindow.DwmSetWindowAttribute(new WindowInteropHelper(w).Handle, 33, ref round, 4); };
        return w;
    }

    /// No note over a full-screen game or presentation, or on a locked PC. 5 = accepts notifications. Some Windows builds answer 0, which Windows doesn't
    /// document: then only the window in front tells, and one that covers its whole screen waits.
    static bool MayNotify() => SHQueryUserNotificationState(out int state) != 0 || state == 5 || state == 0 && !FrontCoversScreen();

    static bool FrontCoversScreen()
    {
        IntPtr h = GetForegroundWindow(); if (h == IntPtr.Zero) return false;
        var name = new System.Text.StringBuilder(64); GetClassName(h, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW") return false;   // the desktop
        if (IsZoomed(h) && (GetWindowLong(h, -16 /*GWL_STYLE*/) & 0x00C00000 /*WS_CAPTION*/) == 0x00C00000) return false;   // an ordinary maximised window
        var m = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetWindowRect(h, out var r) && GetMonitorInfo(MonitorFromWindow(h, 2), ref m) && r.L <= m.All.L && r.T <= m.All.T && r.R >= m.All.R && r.B >= m.All.B;
    }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT All, Work; public int Flags; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
}
