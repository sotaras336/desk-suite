using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DeskDrawer;

/// The Settings window when DeskBar isn't there (⋯ > Settings, Ctrl+,): a copy of DeskBar's shared one (settingswin.cpp) with the pages that work without a taskbar.
/// It reads every value as it opens; nothing is kept in step in the background.
/// Always dark (DeskMode's 0x202226 with its two soft glows), whatever theme the file window wears. Everything applies the moment it changes.
public partial class MainWindow
{
    internal Window? _settingsWin;

    static SolidColorBrush Rgb(uint rgb, byte a = 255) { var b = new SolidColorBrush(Theme.Ui(rgb, a)); b.Freeze(); return b; }   // DeskMode's colours, worn in the app's theme
    static Brush Glow() => Theme.Glow();
    static Brush DmBg => Rgb(0x202226); static Brush DmCard => Rgb(0xFFFFFF, 0x0C); static Brush DmLine => Rgb(0xFFFFFF, 0x14); static Brush DmHover => Rgb(0xFFFFFF, 0x08); static Brush DmText => Rgb(0xFFFFFF); static Brush DmDim => Rgb(0xFFFFFF, 0x9C); static Brush DmSoft => Rgb(0x7FD3FF); static Brush DmBlue => Theme.Duo();   // properties, not fields: the theme can change while the app runs

    TextBlock T(string s, double size, Brush fg, FontWeight? w = null, Thickness? m = null) =>
        new() { Text = s, FontSize = size, Foreground = fg, FontWeight = w ?? FontWeights.Normal, Margin = m ?? new Thickness(0), TextWrapping = TextWrapping.Wrap };
    TextBlock G(string glyph, double size, Brush fg) => new() { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = size, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    /// DeskMode's switch: a pill that fills blue, the knob slides across.
    static Border MakeToggle(bool on, out Action<bool> paint)
    {
        var knob = new Ellipse { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var tt = new TranslateTransform(); knob.RenderTransform = tt;
        var pill = new Border { Width = 42, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 4, 0), Child = knob, VerticalAlignment = VerticalAlignment.Center };
        bool first = true;
        paint = v =>
        {
            pill.Background = v ? DmBlue : Brushes.Transparent; pill.BorderBrush = v ? DmBlue : Rgb(0xFFFFFF, 0xB0); knob.Fill = v ? Brushes.Black : Rgb(0xFFFFFF, 0xD0);
            double to = v ? 20 : 0; if (first) tt.X = to; else tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(130)) { EasingFunction = new QuadraticEase() });
            first = false;
        };
        paint(on); return pill;
    }

    internal void ShowSettings()
    {
        if (DeskSettings.Open("deskdrawer")) return;   // Desk 4.0: one settings window for the suite (DeskBar's); ours only when DeskBar isn't running
        if (_settingsWin != null) { _settingsWin.Activate(); return; }
        var win = new Window { Title = "Desk settings", Owner = this, Width = 980, Height = Math.Clamp(SystemParameters.WorkArea.Height - 80, 560, 780), WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanMinimize, ShowInTaskbar = false, Background = DmBg, Foreground = DmText, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
        win.SourceInitialized += (_, _) => { var h = new WindowInteropHelper(win).Handle; int dark = 1; Native.DwmSetWindowAttribute(h, 20, ref dark, 4); int cap = 0x262220; Native.DwmSetWindowAttribute(h, 35, ref cap, 4); };   // the title bar in the page's colour (COLORREF is BGR)
        win.Closed += (_, _) => _settingsWin = null;
        win.Loaded += (_, _) => ScreenFit.Apply(win);   // its height came from the main screen; DeskDrawer may be on a smaller one
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };

        // ---- builders
        StackPanel? page = null;
        StackPanel Card(string title)
        {
            if (title.Length > 0) page!.Children.Add(T(title, 13.5, Rgb(0xFFFFFF, 0xD8), m: new Thickness(4, 10, 0, 8)));
            var sp = new StackPanel();
            page!.Children.Add(new Border { Background = DmCard, BorderBrush = DmLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 6), Child = sp });
            return sp;
        }
        void Sep(StackPanel card) { if (card.Children.Count > 0) card.Children.Add(new Border { Height = 1, Background = Rgb(0xFFFFFF, 0x0E), Margin = new Thickness(58, 0, 10, 0) }); }
        TapBorder RowBase(StackPanel card, string glyph, string title, string what, UIElement? right)
        {
            Sep(card);
            var disc = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(10), Background = Rgb(0xFFFFFF, 0x10), Child = G(glyph, 16, DmSoft), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(T(title, 15, DmText)); if (what.Length > 0) text.Children.Add(T(what, 13.5, DmDim, m: new Thickness(0, 2, 0, 0)));
            var row = new DockPanel(); DockPanel.SetDock(disc, Dock.Left); row.Children.Add(disc);
            if (right != null) { DockPanel.SetDock(right, Dock.Right); row.Children.Add(right); ((FrameworkElement)right).Margin = new Thickness(14, 0, 0, 0); }
            row.Children.Add(text);
            var hit = new TapBorder { Child = row, Padding = new Thickness(10, 10, 12, 10), CornerRadius = new CornerRadius(10), Background = Brushes.Transparent, Focusable = false };   // focusable once it does something
            System.Windows.Automation.AutomationProperties.SetName(hit, title); if (what.Length > 0) System.Windows.Automation.AutomationProperties.SetHelpText(hit, what);
            card.Children.Add(hit); return hit;
        }
        void Switch(StackPanel card, string glyph, string title, string what, bool on, Action<bool> set)
        {
            var tg = MakeToggle(on, out var paint);
            var hit = RowBase(card, glyph, title, what, tg); hit.Cursor = Cursors.Hand;
            hit.MouseEnter += (_, _) => hit.Background = DmHover; hit.MouseLeave += (_, _) => hit.Background = Brushes.Transparent;
            hit.MouseLeftButtonUp += (_, _) => { on = !on; paint(on); set(on); };
            hit.Focusable = true; A11y.Switch(hit, null, () => on, () => { on = !on; paint(on); set(on); });   // Tab, Space and screen readers flip it too
        }
        Border Btn(string text, string glyph, bool primary, Action act)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (glyph.Length > 0) sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13, Foreground = DmText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            sp.Children.Add(T(text, 13.5, DmText, primary ? FontWeights.SemiBold : FontWeights.Normal));
            var idle = primary ? Glow() : Rgb(0xFFFFFF, 0x10); var over = primary ? Glow() : Rgb(0xFFFFFF, 0x1C);
            var b = new TapBorder { Child = sp, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 8, 16, 9), Background = idle, BorderBrush = primary ? null : DmLine, BorderThickness = new Thickness(primary ? 0 : 1), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            b.MouseEnter += (_, _) => b.Background = over; b.MouseLeave += (_, _) => b.Background = idle; b.MouseLeftButtonUp += (_, _) => act();
            return A11y.Button(b, text, act);
        }
        void Head(string glyph, string title, string sub)
        {
            var tile = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(14), Background = Glow(), Child = G(glyph, 22, DmText), Margin = new Thickness(0, 0, 16, 0) };
            var tx = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            tx.Children.Add(T(title, 28, DmText, FontWeights.SemiBold)); tx.Children.Add(T(sub, 13, DmDim, m: new Thickness(0, 2, 0, 0)));
            var h = new DockPanel { Margin = new Thickness(0, 0, 0, 12) }; DockPanel.SetDock(tile, Dock.Left); h.Children.Add(tile); h.Children.Add(tx);
            page!.Children.Add(h);
        }

        // ---- the pages
        void PageDrawer()
        {
            Head("\uEC50", "DeskDrawer", "Files and folders. Changes apply right away.");
            var a = Card("Instead of File Explorer");
            Switch(a, "", "Open folders with DeskDrawer", "Folders, drives and Win+E open here. Off gives them back to File Explorer.", DefaultApp.IsOn, v => SetDefault(v));
            Switch(a, "", "Also for apps that start File Explorer", "Some apps, like CurseForge, start Explorer themselves. DeskDrawer stops that helper and opens the folder. Turns itself off if an antivirus objects.", _settings.CatchExplorer,
                v => { _settings.CatchExplorer = v; _settings.Save(); });
            Switch(a, "", "Answer other apps' Open and Save", "When Word, Chrome or any app asks where to open or save, DeskDrawer answers instead of Windows' window.", _settings.TakeOverDialogs,
                v => { _settings.TakeOverDialogs = v; DialogSwitch.TakeOver = v; _settings.Save(); });
            var c = Card("What you see");
            Switch(c, "", "Show hidden items", "Hidden and system files are listed, dimmed. Ctrl+H flips it from any folder.", _settings.ShowHidden, v => { if (v != _settings.ShowHidden) ToggleHidden(); });
            Switch(c, "\uE73A", "Tick boxes on items", "A box on each item, to pick several by tapping without Ctrl or Shift.", _settings.TickBoxes, v => { if (v != _settings.TickBoxes) ToggleTickBoxes(); });
            Switch(c, "\uE753", "OneDrive marks", "A small mark on files in OneDrive: online only, on this PC, always kept, syncing.", _settings.CloudMarks, v => { if (v != _settings.CloudMarks) ToggleCloudMarks(); });
            var b = Card("Opening");
            Switch(b, "", "Keep ready in the background", "Closing the window keeps DeskDrawer out of sight, so the next folder opens in about half a second. Uses some memory.", _settings.KeepReady,
                v => { _settings.KeepReady = v; _settings.Save(); Setup.StartAtSignIn(v); ApplyPhoneSetting(keepChanged: true); });
            Switch(b, "\uE8EA", "Open when a phone is plugged in", "The phone shows here once it is unlocked and set to File transfer. Needs Keep ready in the background.", _settings.OpenPhone,
                v => { _settings.OpenPhone = v; _settings.Save(); ApplyPhoneSetting(); });
            var sc = Card("Scrolling");
            RowBase(sc, "", "Scrolling speed", "How far a turn of the wheel or a touchpad swipe moves the folder.", null);
            double[] speeds = { 0.4, 0.7, 1, 1.5 }; string[] names = { "Slower", "Slow", "Normal", "Fast" };
            var strip = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(58, 0, 12, 12) };
            var segs = new List<Border>();
            void Mark() { for (int k = 0; k < segs.Count; k++) { bool on = Math.Abs(speeds[k] - _settings.ScrollSpeed) < 0.01; segs[k].Background = on ? Glow() : Brushes.Transparent; ((TextBlock)segs[k].Child).FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal; } }
            for (int k = 0; k < speeds.Length; k++)
            {
                int n = k; var seg = new TapBorder { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 8, 6, 8), Margin = new Thickness(1), Cursor = Cursors.Hand, Child = new TextBlock { Text = names[k], FontSize = 13, Foreground = DmText, HorizontalAlignment = HorizontalAlignment.Center } };
                seg.MouseLeftButtonUp += (_, _) => { _settings.ScrollSpeed = speeds[n]; Wheel.Speed = speeds[n]; _settings.Save(); Mark(); };
                A11y.Switch(seg, "Scrolling speed: " + names[k], () => Math.Abs(speeds[n] - _settings.ScrollSpeed) < 0.01, () => { _settings.ScrollSpeed = speeds[n]; Wheel.Speed = speeds[n]; _settings.Save(); Mark(); });
                segs.Add(seg); strip.Children.Add(seg);
            }
            Mark();
            sc.Children.Add(new Border { Background = Rgb(0xFFFFFF, 0x0A), CornerRadius = new CornerRadius(10), Padding = new Thickness(3), Margin = new Thickness(58, 0, 12, 12), Child = strip });
            strip.Margin = new Thickness(0);
            var g = Card("Drawing");
            Switch(g, "", "Use the graphics card", "Smoother on very large screens, about 85 MB more memory. From the next start.", _settings.Gpu, v => { _settings.Gpu = v; _settings.Save(); });
        }
        void PageUpdates()
        {
            Head("", "Updates", "Keeping DeskDrawer current.");
            var d = Card("Updates");
            Switch(d, "", "Look for updates once a day", "Only looks. Nothing installs until you press Update.", Updater.Enabled, v => Updater.Enabled = v);
            Sep(d);
            var st = T(Updater.Status.Length > 0 ? Updater.Status : "Not checked yet.", 13, DmDim); st.VerticalAlignment = VerticalAlignment.Center;
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            btns.Children.Add(Btn("Check now", "", false, () => { _userCheck = true; _ = Updater.CheckAsync(); }));
            var upd = Btn("Update now", "", true, UpdateNow); upd.Visibility = Updater.Newer ? Visibility.Visible : Visibility.Collapsed; btns.Children.Add(upd);
            var row = new DockPanel { Margin = new Thickness(12, 10, 4, 10) }; DockPanel.SetDock(btns, Dock.Right); row.Children.Add(btns); row.Children.Add(st); d.Children.Add(row);
            Action changed = () => Dispatcher.BeginInvoke(() => { st.Text = Updater.Status.Length > 0 ? Updater.Status : "Not checked yet."; upd.Visibility = Updater.Newer ? Visibility.Visible : Visibility.Collapsed; });
            Updater.Changed += changed; st.Unloaded += (_, _) => Updater.Changed -= changed;
        }
        TapBorder LinkRow(StackPanel card, string glyph, string title, string what, Action act)
        {
            var chevron = G("\uE76C", 12, Rgb(0xFFFFFF, 0x90));
            var hit = RowBase(card, glyph, title, what, chevron); hit.Cursor = Cursors.Hand; hit.Focusable = true;
            hit.MouseEnter += (_, _) => hit.Background = DmHover; hit.MouseLeave += (_, _) => hit.Background = Brushes.Transparent;
            hit.MouseLeftButtonUp += (_, _) => act();
            return A11y.Button(hit, title, act);
        }
        Action<int> go = _ => { };
        int shown = 0;
        void PageColours()
        {
            Head("\uE790", "Colours", SharedTheme.Separate ? "DeskDrawer's own colour." : "One colour for the whole suite.");
            var c = Card(SharedTheme.Separate ? "DeskDrawer" : "Every app");
            var row = new WrapPanel { Margin = new Thickness(10, 10, 10, 6) };
            foreach (var t in Theme.All)
            {
                var th = t; bool on = Theme.Current.Id == th.Id;
                var dot = t.Id == "dark" ? Theme.ColFor(t, 0x4CC2FF) : t.Id == "light" ? Theme.ColFor(t, 0x1167C4) : t.Kind == 1 ? Color.FromRgb(0x1A, 0x1A, 0x1A) : t.Kind == 2 ? Color.FromRgb(0xF2, 0xF2, 0xF2) : t.Kind == 3 ? Color.FromArgb(0x90, 0x9A, 0xA4, 0xB4) : Theme.ColFor(t, 0x1167C4);
                void Pick() { SetTheme(th.Id); go(shown); }
                var sw = new TapBorder { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Margin = new Thickness(0, 0, 10, 8), Background = new SolidColorBrush(dot), BorderBrush = on ? Brushes.White : Rgb(0xFFFFFF, 0x30), BorderThickness = new Thickness(on ? 3 : 1), Cursor = Cursors.Hand, ToolTip = th.Name };
                sw.MouseLeftButtonUp += (_, _) => Pick();
                row.Children.Add(A11y.Button(sw, th.Name, Pick));
            }
            var any = Btn("Any colour\u2026", "\uE790", false, () => { PickColour(); go(shown); }); any.Margin = new Thickness(0, 0, 0, 8); row.Children.Add(any);
            c.Children.Add(row);
        }
        string tune = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeskTune", "DeskTune.exe");
        void RunTune(string args, bool admin)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tune, args) { UseShellExecute = true, Verb = admin ? "runas" : "" }); }
            catch (Exception ex) { Flash(ex.Message); }   // the administrator prompt was refused, or the file went away
        }
        void PageTune()
        {
            Head("\uE9F5", "DeskTune", "Makes Windows lighter. Everything it changes is written down and can be put back.");
            if (!System.IO.File.Exists(tune)) { RowBase(Card("DeskTune"), "\uE896", "DeskTune isn't installed", "It comes with the newest Desk release.", null); return; }
            var c = Card("Your changes");
            LinkRow(c, "\uE8A7", "Open DeskTune", "Choose what to switch off.", () => RunTune("", false));
            LinkRow(c, "\uE777", "Put everything back", "Opens DeskTune and undoes every change it made (it asks first).", () => RunTune("--undoall", false));
            LinkRow(Card("Administrator"), "\uE7EF", "Unlock services", "Opens DeskTune as administrator: services and machine-wide switches need it.", () => RunTune("", true));
        }
        void PageHelp()
        {
            Head("\uE897", "Help", "Reporting a problem.");
            LinkRow(Card("Report a problem"), "\uE8A7", "Open the bug form in the browser", "Works for all Desk apps.", () =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://docs.google.com/forms/d/e/1FAIpQLSerXcJ-ztyA7ffOJmqfYZWivIRIr5ByGf7IG-ByocP2SqNf3A/viewform") { UseShellExecute = true }); }
                catch (Exception ex) { Flash(ex.Message); }
            });
        }
        var pages = new (string Glyph, string Name, string Group, Action Build)[] { ("\uE790", "Colours", "LOOK", PageColours), ("\uEC50", "DeskDrawer", "YOUR APPS", PageDrawer), ("\uE9F5", "DeskTune", "", PageTune), ("\uE895", "Updates", "SUITE", PageUpdates), ("\uE897", "Help", "", PageHelp) };
        // every setting by name, with a few extra words people might type
        var find = new (int Page, string Title, string Words)[] {
            (0, "Colours", "color theme accent dark light pink blue black white glass"),
            (1, "Open folders with DeskDrawer", "explorer default win e"), (1, "Also for apps that start File Explorer", "curseforge antivirus open folder"), (1, "Answer other apps' Open and Save", "dialog file picker save as"), (1, "Show hidden items", "system files"), (1, "Tick boxes on items", "checkbox touch select several"), (1, "OneDrive marks", "cloud status badge icons online only sync"),
            (1, "Keep ready in the background", "fast memory startup"), (1, "Scrolling speed", "wheel touchpad"), (1, "Use the graphics card", "gpu smooth"),
            (2, "Put everything back", "undo restore"), (2, "Unlock services", "administrator admin"), (3, "Look for updates once a day", "update version"), (4, "Report a bug", "problem feedback form") };

        // ---- the frame: glows, rail, page
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var nav = new List<(Border Item, Border Bar)>();
        void Show(int i)
        {
            shown = i;
            for (int k = 0; k < nav.Count; k++) { nav[k].Item.Background = k == i ? Rgb(0xFFFFFF, 0x14) : Brushes.Transparent; nav[k].Item.Tag = k == i; nav[k].Bar.Background = k == i ? Glow() : Brushes.Transparent; }
            page = new StackPanel { Margin = new Thickness(40, 34, 40, 34) }; pages[i].Build(); scroll.Content = page; scroll.ScrollToTop();
        }
        go = Show;
        void Search(string q)
        {
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) { Show(shown); return; }
            page = new StackPanel { Margin = new Thickness(40, 34, 40, 34) };
            Head("\uE721", "Search", "Results for \"" + q + "\".");
            var hits = find.Where(f => words.All(w => (f.Title + " " + f.Words + " " + pages[f.Page].Name).Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
            var c = Card("");
            if (hits.Count == 0) RowBase(c, "\uE721", "Nothing found", "Try another word, like \"update\" or \"colour\".", null);
            foreach (var f in hits) LinkRow(c, "\uE721", f.Title, "In " + pages[f.Page].Name, () => Show(f.Page));
            scroll.Content = page; scroll.ScrollToTop();
        }
        var rail = new DockPanel { Width = 272, Margin = new Thickness(18, 22, 16, 18) };
        {
            var id = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 22) };
            id.Children.Add(new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(10), Background = DmBlue, Child = G("", 19, Brushes.Black), Margin = new Thickness(0, 0, 12, 0) });
            var tx = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; tx.Children.Add(T("Desk", 16, DmText, FontWeights.SemiBold)); tx.Children.Add(T("Settings", 12, DmDim)); id.Children.Add(tx);
            DockPanel.SetDock(id, Dock.Top); rail.Children.Add(id);
            var box = new TextBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = DmText, CaretBrush = DmText, FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(box, "Search settings");
            var hint = T("Search settings", 15, DmDim, m: new Thickness(2, 0, 0, 0)); hint.IsHitTestVisible = false; hint.VerticalAlignment = VerticalAlignment.Center;
            var glass = G("\uE721", 13, DmSoft); glass.Margin = new Thickness(0, 0, 8, 0);
            var line2 = new DockPanel(); DockPanel.SetDock(glass, Dock.Left); line2.Children.Add(glass); line2.Children.Add(new Grid { Children = { box, hint } });
            var search = new Border { Child = line2, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 14), Background = Rgb(0xFFFFFF, 0x10), BorderBrush = DmLine, BorderThickness = new Thickness(1) };
            box.TextChanged += (_, _) => { hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Search(box.Text); };
            DockPanel.SetDock(search, Dock.Top); rail.Children.Add(search);
            var menu = new StackPanel();
            for (int i = 0; i < pages.Length; i++)
            {
                int n = i;
                var bar = new Border { Width = 3, Height = 18, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 12, 0) };
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                var g = G(pages[i].Glyph, 18, DmSoft); g.Width = 20; g.Margin = new Thickness(0, 0, 12, 0);
                sp.Children.Add(bar); sp.Children.Add(g); sp.Children.Add(T(pages[i].Name, 15, DmText));
                var item = A11y.Button(new TapBorder { Child = sp, CornerRadius = new CornerRadius(10), Padding = new Thickness(0, 10, 12, 10), Margin = new Thickness(0, 0, 0, 4), Background = Brushes.Transparent, Cursor = Cursors.Hand }, pages[i].Name, () => { box.Clear(); Show(n); });
                item.MouseEnter += (_, _) => { if (item.Tag is not true) item.Background = Rgb(0xFFFFFF, 0x0C); };
                item.MouseLeave += (_, _) => { if (item.Tag is not true) item.Background = Brushes.Transparent; };
                item.MouseLeftButtonUp += (_, _) => { box.Clear(); Show(n); };
                if (pages[i].Group.Length > 0) menu.Children.Add(T(pages[i].Group, 12, Rgb(0xFFFFFF, 0x80), FontWeights.SemiBold, new Thickness(8, i == 0 ? 4 : 14, 0, 6)));
                menu.Children.Add(item); nav.Add((item, bar));
            }
            var foot = T("Changes apply right away.", 12, DmDim, m: new Thickness(8, 0, 0, 0)); DockPanel.SetDock(foot, Dock.Bottom); rail.Children.Add(foot);
            // an update that is out shows on every page, not only on Updates (nobody looks at the window's status bar from in here)
            var railUpd = Btn("Update now", "", true, UpdateNow); railUpd.HorizontalAlignment = HorizontalAlignment.Stretch; railUpd.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(railUpd, Dock.Bottom); rail.Children.Add(railUpd);
            rail.Children.Add(new ScrollViewer { Content = menu, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });   // last child: takes what is left
            void ShowRailUpd() => railUpd.Visibility = Updater.Newer && !Updater.Busy ? Visibility.Visible : Visibility.Collapsed;
            ShowRailUpd(); Action railChanged = () => Dispatcher.BeginInvoke(ShowRailUpd); Updater.Changed += railChanged; win.Closed += (_, _) => Updater.Changed -= railChanged;
        }
        var main = new DockPanel(); DockPanel.SetDock(rail, Dock.Left); main.Children.Add(rail);
        var line = new Border { Width = 1, Background = Rgb(0xFFFFFF, 0x0E) }; DockPanel.SetDock(line, Dock.Left); main.Children.Add(line);
        main.Children.Add(scroll);
        var root = new Grid { Background = DmBg };
        RadialGradientBrush Soft(uint rgb, byte a, double x, double y, double rx, double ry) { var r = new RadialGradientBrush(Theme.Ui(rgb, a), Theme.Ui(rgb, 0)) { Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = rx, RadiusY = ry }; r.Freeze(); return r; }
        root.Children.Add(new Border { Background = Soft(0x1167C4, 0x60, 0, 0, 0.55, 0.45), IsHitTestVisible = false });   // DeskMode's two soft glows
        root.Children.Add(new Border { Background = Soft(0x1FA7B9, 0x40, 1, 1, 0.6, 0.5), IsHitTestVisible = false });
        root.Children.Add(main);
        int start = int.TryParse(Environment.GetEnvironmentVariable("DD_SETPAGE"), out var sp0) ? Math.Clamp(sp0, 0, pages.Length - 1) : 1;   // dev: which page --settingsshot shows
        Show(start);
        win.Content = root;
        _settingsWin = win; win.Show();
    }
}
