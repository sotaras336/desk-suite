using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static DeskDrawer.Native;

namespace DeskDrawer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TabState> _tabs = new();
    private TabState _tab = null!;
    private readonly Settings _settings = Settings.Load();
    private FileSystemWatcher? _watch;
    private readonly DispatcherTimer _reload = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _binding;
    private Point _dragStart; private FileEntry? _dragItem, _pendingSingle;
    private System.Windows.Point _menuScreen;
    private ContextMenu? _lastMenu;
    private const string Placeholder = "<loading>";
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private bool _previewOpen;
    private string _sortKey = "Name"; private bool _sortAsc = true;
    private static readonly string[] ColumnNames = { "Name", "Date modified", "Type", "Size" };

    private void OnDrivesChanged() => Dispatcher.BeginInvoke(() => { SyncTreeDrives(); if (_tab?.Current is ThisPcTag or HomeTag && !_tab.Loading) ShowHome(); });

    public MainWindow() : this(null) { }
    public MainWindow(PickRequest? pick)
    {
        _pick = pick; PrewarmDrives();
        InitializeComponent();
        ((System.Collections.Specialized.INotifyCollectionChanged)List.Items).CollectionChanged += (_, _) => ThumbsSoon();   // filtering, re-sorting, grouping: different files are on screen, without any scrolling
        DrivesChanged += OnDrivesChanged; Closed += (_, _) => DrivesChanged -= OnDrivesChanged; Closed += (_, _) => StopWatchingForRemoval();
        Wheel.Speed = _settings.ScrollSpeed; Wheel.Attach(HomePane); Tree.Loaded += (_, _) => { if (FindScroll(Tree) is { } ts) Wheel.Attach(ts); };   // scroll by the wheel's own movement (a touchpad flew)
        HomePane.PreviewMouseLeftButtonUp += (_, _) => _cardClickAt = Environment.TickCount64;   // a click on a card of Home / This PC / Quick access / Recent: see SwallowCardContinuation
        BuildCommandBar(); InitFilterBar(); Activated += (_, _) => { UpdateCommands(); SyncCut(); };   // the clipboard may have changed while we were in the background
        _grid = (GridView)List.View; _rowsPanel = List.ItemsPanel;
        _iconSize = _settings.IconSize; _zoom = 1; _groupBy = _settings.GroupBy;   // zoom now steps through the views instead of scaling
        SetViewMode(App.ForcedView ?? _settings.ViewMode); ApplyZoom(); 
        List.PreviewMouseWheel += List_Wheel;
        Updater.Changed += () => Dispatcher.BeginInvoke(ShowUpdate); ShowUpdate();
        if (App.SnapshotFile == null)
        {
            var wa = SystemParameters.WorkArea;   // layout units shrink as scaling grows (a 1080p screen at 150% is ~1280 x 670): never open larger than the screen
            Width = Math.Min(_settings.Width, wa.Width - 24); Height = Math.Min(_settings.Height, wa.Height - 24); if (_settings.Maximized) WindowState = WindowState.Maximized;
        }
        TabStrip.ItemsSource = _tabs;
        _sortKey = _settings.SortKey; _sortAsc = _settings.SortAscending; UpdateSortHeaders();
        List.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(Header_Click));
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); UpdatePreview(); };
        SetPreview(App.SnapshotFile != null);   // the preview pane starts closed; Alt+P or View opens it
        SourceInitialized += (_, _) => { if (App.Background && _pick == null) Cloak(true); ApplyChrome(); HwndSource.FromHwnd(Hwnd)!.AddHook(CaptionHook); HearPhones(); OnStateChanged(); };
        if (App.Background && _pick == null) { ShowActivated = false; _maxAfterWarmUp = WindowState == WindowState.Maximized; WindowState = WindowState.Normal; ContentRendered += WarmedUp; }   // WPF refuses a maximised window that doesn't take the focus
        StateChanged += (_, _) => { if (_pick != null && WindowState == WindowState.Minimized) { WindowState = WindowState.Normal; return; } OnStateChanged(); };   // something outside minimised a picker anyway: never leave it as a strip
        Loaded += (_, _) => { if (App.SnapshotFile == null && App.UiTest == null && _pick == null) ScreenFit.Apply(this); };   // sized above from the MAIN screen: keep it inside the screen it actually opened on
        DpiChanged += (_, _) => ThumbsSoon();   // moved to a screen with other scaling: pictures at that screen's sharpness, not stretched
        MouseMove += (_, _) => MaxBtn.Tag = null;   // back in the client area: no longer over the (hit-test) maximise button
        List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ThumbsAfterScroll)); Loaded += (_, _) => { Start(); PhoneEdit.CleanOnce(); ShellNew.Preload(); ShellMenu.WarmUp(); _ = OpenWithApps.IndexAsync(); };
        Closing += (_, e) => { if (_pick == null || Result == null) KeepTypedName(); if (_pick != null) { e.Cancel = PickClosing(); return; }   /* a picker window: nothing of yours is saved, and it really closes */ SaveSession(); if (App.Resident && _settings.KeepReady && !App.Quitting) { e.Cancel = true; GoToBackground(); } else if (HoldForJobs()) e.Cancel = true; else if (!App.Resident) HandOverPhoneEdits(); };
        PreviewKeyDown += Window_PreviewKeyDown;
        PreviewMouseDown += (_, e) => { if (e.ChangedButton == MouseButton.XButton1) { GoBack(); e.Handled = true; } else if (e.ChangedButton == MouseButton.XButton2) { GoForward(); e.Handled = true; } };   // the mouse's back / forward buttons
        _reload.Tick += (_, _) => { _reload.Stop(); RefreshActive(); };
        BuildTree();
        if (_pick != null) PickInit();
        InitColumnWidths(); InitTicks();   // after PickInit: it decides whether several items can be picked
    }

    // Cached: the shell operations ask for the owner window from a worker thread, and WPF refuses WindowInteropHelper.Handle off the UI thread
    // (that exception was swallowed by the task, so Delete silently did nothing). Set on the UI thread once the window exists.
    private IntPtr _hwnd;
    private IntPtr Hwnd => _hwnd != IntPtr.Zero ? _hwnd : (_hwnd = new WindowInteropHelper(this).Handle);

    // ---------- window chrome: title bar in the theme colour, glass backdrop ----------

    private static System.Windows.Media.Color Lighter(System.Windows.Media.Color c) => System.Windows.Media.Color.FromRgb((byte)(c.R + (255 - c.R) * 0.28), (byte)(c.G + (255 - c.G) * 0.28), (byte)(c.B + (255 - c.B) * 0.28));
    private static int ColorRef(System.Windows.Media.Color c) => c.R | (c.G << 8) | (c.B << 16);

    private void ApplyChrome()
    {
        var h = Hwnd;
        int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4);   // DWMWA_WINDOW_CORNER_PREFERENCE = round: a borderless window gets square corners unless asked
        int dark = Theme.IsLight ? 0 : 1; DwmSetWindowAttribute(h, 20, ref dark, 4);
        if (Theme.IsGlass)
        {
            HwndSource.FromHwnd(h)!.CompositionTarget.BackgroundColor = Colors.Transparent;
            System.Windows.Shell.WindowChrome.GetWindowChrome(this).GlassFrameThickness = new Thickness(-1);   // keep the acrylic behind the whole window
            var m = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 }; DwmExtendFrameIntoClientArea(h, ref m);
            int acrylic = 3; DwmSetWindowAttribute(h, 38, ref acrylic, 4); _glassOn = true;
        }
        else
        {
            if (_glassOn)   // switched away from glass: give the window its solid frame back
            {
                System.Windows.Shell.WindowChrome.GetWindowChrome(this).GlassFrameThickness = new Thickness(0, 0, 0, 1);   // the 1 px keeps the window shadow
                var none = new MARGINS(); DwmExtendFrameIntoClientArea(h, ref none);
                int off = 1; DwmSetWindowAttribute(h, 38, ref off, 4); HwndSource.FromHwnd(h)!.CompositionTarget.BackgroundColor = Colors.Black; _glassOn = false;
            }
            int cap = ColorRef(StripColour()), txt = ColorRef(((SolidColorBrush)FindResource("Fg")).Color);
            DwmSetWindowAttribute(h, 35, ref cap, 4); DwmSetWindowAttribute(h, 36, ref txt, 4); int edge = ColorRef(Lighter(StripColour())); DwmSetWindowAttribute(h, 34, ref edge, 4);   // a visible outline: same colour as the strip made the window edge vanish into dark backgrounds
        }
    }

    private bool _glassOn;

    // ---------- our own title bar: the tab strip, plus minimise / maximise / close ----------

    private void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object s, RoutedEventArgs e) => ToggleMax();
    private void Close_Click(object s, RoutedEventArgs e) => Close();
    private void ToggleMax() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// A maximised borderless window hangs over the screen edge by its resize frame: pad it back in. Also swaps the maximise / restore glyph.
    private void OnStateChanged()
    {
        bool max = WindowState == WindowState.Maximized;
        double k = VisualTreeHelper.GetDpi(this).DpiScaleX, f = (GetSystemMetrics(32) + GetSystemMetrics(92)) / k;   // SM_CXSIZEFRAME + SM_CXPADDEDBORDER
        Root.Margin = max ? new Thickness(f) : new Thickness(0);
        MaxBtn.Content = max ? "" : ""; MaxBtn.ToolTip = max ? "Restore" : "Maximise";
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);

    /// Windows 11 shows its snap layouts when the pointer rests on a window's maximise button, which it recognises by hit-test: so we answer HTMAXBUTTON there
    /// and do the click ourselves.
    private IntPtr CaptionHook(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WM_NCHITTEST = 0x84, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2, HTMAXBUTTON = 9, WM_MOUSEACTIVATE = 0x21, WM_CAPTURECHANGED = 0x215, WM_LBUTTONUP = 0x202;
        if (msg == 0x219 /*WM_DEVICECHANGE*/ && w.ToInt64() is 0x8000 or 0x8004 /*a disk arrived or left*/ && !(l != IntPtr.Zero && Marshal.ReadInt32(l, 4) == 5 /*a phone notice: SyncTreePhones rereads*/)) { if (l != IntPtr.Zero && Marshal.ReadInt32(l, 4) == 2 /*a volume*/) CardSlots.Moved((uint)Marshal.ReadInt32(l, 12), w.ToInt64() == 0x8000); CardSlots.CheckAll(); RereadDrives(); }
        if (msg == 0x219 && (w.ToInt64() is 0x8001 /*may I remove it?*/ or 0x8004 || w.ToInt64() == 0x8006 && VolumeLock(l))) DriveLeaving(l);   // MainWindow.Removal.cs
        if (msg == 0x219 && w.ToInt64() is 0x8000 or 0x8004) PhoneDevice(l, w.ToInt64() == 0x8000);   // MainWindow.Phone.cs
        if (msg == 0x112 /*WM_SYSCOMMAND*/ && _pick != null && (w.ToInt64() & 0xFFF0) == 0xF020 /*SC_MINIMIZE*/) { handled = true; return IntPtr.Zero; }   // a picker is never minimised (see PickInit)
        if (msg == WM_MOUSEACTIVATE) { if (OnMouseActivate(l, out var answer)) { handled = true; return answer; } }   // see MainWindow.DragBehind.cs
        else if (msg == WM_LBUTTONUP && _lazyPress) Dispatcher.BeginInvoke(() => EndLazyPress(true));   // after WPF has handled the release itself; a release WPF never routes (no capture) still ends the press
        else if (msg == WM_CAPTURECHANGED && _lazyPress && l == IntPtr.Zero) Dispatcher.BeginInvoke(() => { if (Mouse.LeftButton != MouseButtonState.Pressed) EndLazyPress(false); });
        else if (msg == WM_NCHITTEST)
        {
            bool over = OverMax(l); MaxBtn.Tag = over ? "hover" : null;
            if (over) { handled = true; return (IntPtr)HTMAXBUTTON; }
        }
        else if ((msg == WM_NCLBUTTONDOWN || msg == WM_NCLBUTTONUP) && w.ToInt32() == HTMAXBUTTON)
        {
            handled = true; if (msg == WM_NCLBUTTONUP) { MaxBtn.Tag = null; ToggleMax(); }
        }
        return IntPtr.Zero;
    }

    private bool OverMax(IntPtr l)
    {
        if (!MaxBtn.IsVisible) return false;
        long v = l.ToInt64(); int x = (short)(v & 0xFFFF), y = (short)((v >> 16) & 0xFFFF);
        var a = MaxBtn.PointToScreen(new Point(0, 0)); var b = MaxBtn.PointToScreen(new Point(MaxBtn.ActualWidth, MaxBtn.ActualHeight));
        return x >= a.X && x < b.X && y >= a.Y && y < b.Y;
    }

    // ---------- start / session ----------

    /// The title bar can only be one colour: the strip's own, or the left end of its fade.
    private Color StripColour() => FindResource("StripBg") is LinearGradientBrush g ? g.GradientStops[0].Color : ((SolidColorBrush)FindResource("StripBg")).Color;

    private void Start()
    {
        OpenTabs(_pick != null ? new List<string> { _pick.Folder } : App.StartPaths);
        if (App.SnapshotFile != null)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += (_, _) => { t.Stop();
                if (App.SelectName != null && _tab.Entries?.FirstOrDefault(x => x.Name == App.SelectName) is { } sn) { List.SelectedItems.Clear(); List.SelectedItems.Add(sn); }
                if (App.ShowMenu) { if (_tab.Entries is { Count: > 0 } && !App.BgMenu) { List.SelectedItems.Clear(); List.SelectedItems.Add(_tab.Entries[0]); } ShowMenu(); } var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) }; t2.Tick += (_, _) => { t2.Stop(); Snapshot(App.SnapshotFile); Application.Current.Shutdown(); }; t2.Start(); };
            t.Start();
        }
    }

    /// The folders asked for, or else the tabs open last time (This PC, Home... included; searches aren't re-run), or else Documents.
    private void OpenTabs(IEnumerable<string> asked)
    {
        var pick = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // a file path asked for = its folder, with that file selected ("Open file location")
        asked = asked.Select(p => { if (!IsVirtual(p) && Reach.File(p) && Path.GetDirectoryName(p) is { } d) { pick[d] = p; return d; } return p; }).ToList();
        var paths = asked.Where(p => IsVirtual(p) || Reach.Dir(p)).ToList(); int active = paths.Count - 1, partner = -1;
        if (paths.Count == 0 && App.SnapshotFile == null && _pick == null)
        {
            // the saved tabs whose folders are still there; kept = their numbers in the saved list, so the active tab and the split's other tab are found again
            var kept = Enumerable.Range(0, _settings.Tabs.Count).Where(i => IsPage(_settings.Tabs[i]) || Reach.Dir(_settings.Tabs[i])).ToList();
            paths = kept.Select(i => _settings.Tabs[i]).ToList();
            active = TabMath.Remap(kept, _settings.ActiveTab) is var a and >= 0 ? a : Math.Min(_settings.ActiveTab, paths.Count - 1);
            partner = TabMath.Remap(kept, _settings.SplitWith);
        }
        if (paths.Count == 0) paths.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        foreach (var p in paths) { AddTab(p); if (pick.TryGetValue(p, out var f)) _tabs[^1].SelectAfterLoad.Add(f); }
        Activate(_tabs[Math.Clamp(active, 0, _tabs.Count - 1)]);
        if (partner >= 0) RestoreSplit(partner);
    }

    private bool _closeWhenIdle;

    /// Closing the only window of this process would end it, and a copy or zip with it: the window stays (hidden; in sight for a zip, whose progress is here) until the job is done.
    private bool HoldForJobs()
    {
        if (!Jobs.Busy || Application.Current.Windows.OfType<MainWindow>().Any(x => x != this && x._pick == null)) return false;
        if (_zipCts != null) { Flash("Still working on the archive. Esc stops it, or close again when it is done"); return true; }
        _closeWhenIdle = true; Hide();
        Jobs.WhenIdle(() => { if (!_closeWhenIdle) return; _closeWhenIdle = false; Close(); });
        return true;
    }

    // ---------- kept ready in the background ----------

    /// Closing the window keeps DeskDrawer running out of sight, like File Explorer, so the next folder opens in about half a second instead of
    /// a ~2.5 s cold start. The tabs and their lists are dropped while it waits.
    private void GoToBackground()
    {
        Hide();
        foreach (var t in _tabs) { t.Cts?.Cancel(); t.Usage?.Stop(); }
        Thumbs.Request(Array.Empty<FileEntry>(), 0);   // drop the thumbnails still waiting for the closed folder
        SharedIndex.Release();   // the map of DeskBar's file list goes back to the system while we sleep
        SetSplit(false); _tabs.Clear(); _tab = new TabState();
        List.ItemsSource = null; HomeContent.Children.Clear();
        _watch?.Dispose(); _watch = null; _reload.Stop(); _previewTimer.Stop(); StopWatchingForRemoval();
        // The lists are freed, but the working set is NOT emptied any more: that pushed every page of WPF and of our own code out too, and when Windows had since
        // reused that memory the next open read it all back from disk (the "sometimes takes a few seconds"). Windows trims a hidden app by itself if it needs the room.
        Dispatcher.BeginInvoke(() => GC.Collect(2, GCCollectionMode.Forced, true, true), DispatcherPriority.ApplicationIdle);   // not Aggressive: that also handed the freed memory back to Windows, and the next Save / Open picker (same process) paid to fetch it again
    }

    /// Sign-in start: the window draws once while cloaked (so WPF and our code are loaded and compiled), lets the file list draw too, then waits hidden.
    private void WarmedUp(object? s, EventArgs e)
    {
        ContentRendered -= WarmedUp;
        _warm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; _warm.Tick += (_, _) => EndWarmUp(); _warm.Start();
    }

    private DispatcherTimer? _warm; private bool _maxAfterWarmUp;

    /// Shows the hidden window again with these folders (none = the last session).
    private void Wake(IEnumerable<string> paths)
    {
        OpenTabs(paths);
        if (_maxAfterWarmUp) { _maxAfterWarmUp = false; WindowState = WindowState.Maximized; }
        Show();
    }

    private void EndWarmUp()
    {
        ContentRendered -= WarmedUp; _warm?.Stop(); _warm = null;
        GoToBackground(); Cloak(false); ShowActivated = true; App.Background = false;
    }

    private void Cloak(bool on) { int v = on ? 1 : 0; DwmSetWindowAttribute(Hwnd, 13 /*DWMWA_CLOAK*/, ref v, 4); }


    private void SaveSession()
    {
        if (App.SnapshotFile != null || App.UiTest != null) return;
        _settings.Tabs = _tabs.Select(t => t.Current ?? HomeTag).ToList(); _settings.ActiveTab = Math.Max(0, _tabs.IndexOf(_tab));   // every tab, so the numbers below still point at the right ones
        SaveSplit();   // split view: which tab is on the other side (MainWindow.Split.cs)
        _settings.Maximized = WindowState == WindowState.Maximized;
        _settings.PreviewOpen = _previewOpen; if (_previewOpen && PreviewCol.ActualWidth > 120) _settings.PreviewWidth = PreviewCol.ActualWidth;
        _settings.Theme = Theme.FullId;   // sort and view are saved per folder (Folders)
        var b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds; _settings.Width = b.Width; _settings.Height = b.Height;
        _settings.Save();
    }

    private void Snapshot(string file)
    {
        var root = (FrameworkElement)Content; var dpi = VisualTreeHelper.GetDpi(root);
        var rtb = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        var back = new DrawingVisual();   // the window's own background is not part of its content: paint it first
        using (var dc = back.RenderOpen()) dc.DrawRectangle((Brush)FindResource("WinBg"), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        rtb.Render(back); rtb.Render(root);
        Save(rtb, file);
        if (_lastMenu is { IsOpen: true } m && m.ActualWidth > 0)
        {
            var mb = new RenderTargetBitmap((int)(m.ActualWidth * dpi.DpiScaleX), (int)(m.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var mbg = new DrawingVisual(); using (var dc = mbg.RenderOpen()) dc.DrawRectangle((Brush)FindResource("WinBg"), null, new Rect(0, 0, m.ActualWidth, m.ActualHeight));
            mb.Render(mbg); mb.Render(m); Save(mb, file + ".menu.png");
        }
        File.WriteAllText(file + ".txt", $"theme={Theme.Current.Id} tabs={_tabs.Count} folder={_tab.Current} items={_tab.View?.Count} pins={_quick?.Items.Count} nav={string.Join("|", Tree.Items.OfType<TreeViewItem>().Select(t => ((t.Header as StackPanel)?.Children[1] as TextBlock)?.Text))} pinErr={Pinned.LastError} size={root.ActualWidth}x{root.ActualHeight}");
    }

    private static void Save(BitmapSource bs, string file)
    {
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bs));
        using var fs = File.Create(file); enc.Save(fs);
    }

    // ---------- tabs ----------

    private void AddTab(string path)
    {
        var t = new TabState(); if (_pick != null) t.Shows = PickShows; _tabs.Add(t); NavigateTab(t, path, push: false);
    }

    private void Activate(TabState t)
    {
        if (t != _tab) KeepTypedName();
        bool swap = SplitOn && t == _partner && _tabs.Contains(_tab);   // split view: picking the other side's tab makes that side the one you work on
        if (swap) { _partner = _tab; _activeRight = !_activeRight; }
        foreach (var x in _tabs) { x.IsActive = x == t; x.IsPartner = SplitOn && x == _partner; }
        if (t != _tab) _armed = new();   // a filter waiting for words belongs to the tab it was chosen on
        var was = _tab; _tab = t; BindTab();
        if (t.Stale) { t.Stale = false; if (t.Current != null && !t.Loading) { if (IsSearch(t.Current)) PruneSearch(t); else LoadTab(t); } }
        else if (t != was) RefreshActive();   // only the folder on screen is watched: merge in what happened in this one meanwhile
        if (SplitOn) { LayoutPanes(); BindPeer(); }
    }

    private void CloseTab(TabState t)
    {
        if (_tabs.Count == 1) { Close(); return; }
        if (t == _tab) KeepTypedName();
        if (SplitOn && (t == _tab || t == _partner)) { var keep = t == _tab ? _partner! : _tab; SetSplit(false); if (t == _tab) Activate(keep); }   // closing either side ends split view
        int i = _tabs.IndexOf(t); t.Cts?.Cancel(); t.Usage?.Stop(); _tabs.Remove(t); if (t.Current != null) _closed.Push(t.Current);
        if (t == _tab) Activate(_tabs[Math.Min(i, _tabs.Count - 1)]);
    }

    private static TabState? TabOf(object sender) => (sender as FrameworkElement)?.DataContext as TabState;
    private void Tab_Down(object s, MouseButtonEventArgs e) { if (TabOf(s) is { } t) { if (t != _tab) Activate(t); _dragTab = t; } }
    private void Tab_MiddleDown(object s, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Middle && TabOf(s) is { } t) { CloseTab(t); e.Handled = true; } }
    // dragging files over a tab opens it (so you can aim at a folder inside); dropping on the tab itself moves / copies into its folder
    private void Tab_DragEnter(object s, DragEventArgs e) { if (TabOf(s) is { } t && t != _tab) Activate(t); }
    private void Tab_DragOver(object s, DragEventArgs e)
    {
        e.Effects = TabOf(s) is { Current: { } dir } && !IsVirtual(dir) && Dropped(e.Data) is { Length: > 0 } src ? EffectFor(src, dir, e.KeyStates) : DragDropEffects.None;
        e.Handled = true;
    }
    private void Tab_Drop(object s, DragEventArgs e) { if (TabOf(s) is { Current: { } dir } && !IsVirtual(dir)) DoDrop(e, dir); e.Handled = true; }

    private void TabClose_Click(object s, RoutedEventArgs e) { if (TabOf(s) is { } t) CloseTab(t); e.Handled = true; }
    private void NewTab_Click(object s, RoutedEventArgs e) => NewTab(_tab.Current);

    private void NewTab(string? path)
    {
        path ??= Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        AddTab(path); Activate(_tabs[^1]);
    }

    /// Shows the active tab: its path, its filter, its list, and what is selected afterwards (after a paste, a new folder...).
    private void BindTab()
    {
        ApplyFolderView();
        _binding = true;
        if (!Address.IsKeyboardFocusWithin) Address.Text = _tab.Current ?? ""; BuildCrumbs();   /* not while you are typing in it: a refresh of the folder (files appearing) used to wipe what you typed */ ShowUsageColumns(false); ShowFolderColumn(InSearch || InBin); ShowUsageColumns(InUsage); if (Search.Text.Trim() != _tab.Filter) Search.Text = _tab.Filter; SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = _tab.View; _binding = false;
        UpdateNavButtons(); UpdateCommands();
        Title = _tab.Title + " - DeskDrawer";
        Message.Visibility = Visibility.Collapsed;
        if (_tab.Loading) Status.Text = Places.IsNet(_tab.Current) ? "Looking on the network… Windows can take up to 30 seconds" : "Loading…";
        else
        {
            if (_tab.Error != null) { Message.Text = _tab.Error; Message.Visibility = Visibility.Visible; }
            else if (_tab.Entries is { Count: 0 }) { Message.Text = Places.EmptyText(_tab.Current) ?? "This folder is empty"; Message.Visibility = Visibility.Visible; }
            UpdateStatus();
        }
        SelectionStatus.Text = ""; PreviewSoon();
        if (_tab.Entries != null)
        {
            if (!_tab.IconsRequested) { _tab.IconsRequested = true; IconCache.Request(_tab.Entries); }
            ThumbsSoon();
            if (_tab.SelectAfterLoad.Count > 0)
            {
                var want = _tab.Entries.Where(en => _tab.SelectAfterLoad.Contains(en.FullPath)).ToList(); SetSelected(List, want);
                _tab.SelectAfterLoad.Clear(); if (want.Count > 0) List.ScrollIntoView(want[0]);
            }
            if (_tab.RenameAfterLoad is { } rp) { _tab.RenameAfterLoad = null; if (_tab.Entries.FirstOrDefault(x => string.Equals(x.FullPath, rp, StringComparison.OrdinalIgnoreCase)) is { } re) BeginRename(re); }
        }
        ResetWatcher(); ShowSearchBar(); UpdateFilterBar();
        bool home = InHome;
        HomePane.Visibility = home ? Visibility.Visible : Visibility.Collapsed; List.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        if (_previewOpen)   // nothing to preview on Home: give the cards the room, keep the setting
        {
            PreviewCol.Width = new GridLength(home ? 0 : _settings.PreviewWidth); PreviewSplitCol.Width = new GridLength(home ? 0 : 6);
            Preview.Visibility = PreviewSplit.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        }
        if (home) { Message.Visibility = Visibility.Collapsed; if (!_tab.Loading) ShowHome(); }
    }

    // ---------- navigation ----------

    private void Navigate(string path, bool push = true) => NavigateTab(_tab, path, push);

    /// "Home" is not a real folder: it lists the folders pinned in Quick access.
    private const string HomeTag = "shell:Home";
    private const string QuickTag = "shell:QuickAccess", ThisPcTag = "shell:ThisPC", RecentTag = "shell:Recent";
    private static readonly Dictionary<string, (string Title, string Glyph)> Pages = new()
    {
        [HomeTag] = ("Home", "\uE80F"), [QuickTag] = ("Quick access", "\uE734"), [ThisPcTag] = ("This PC", "\uE7F8"), [RecentTag] = ("Recent", "\uE81C"), [Places.LibrariesTag] = ("Libraries", "\uE8F1"),
    };
    /// Home, Quick access, This PC, Recent: pages of cards instead of a file list.
    private static bool IsPage(string? p) => p != null && Pages.ContainsKey(p);
    private bool InHome => IsPage(_tab.Current);
    /// "search:<folder>?<words>": everything under <folder> whose name contains <words> (Enter in the filter box). '?' can't be in a path, so it splits safely.
    private const string SearchTag = "search:";
    private static bool IsSearch(string? p) => p?.StartsWith(SearchTag, StringComparison.Ordinal) == true;
    private static (string Root, string Query) SearchParts(string p) { int q = p.IndexOf('?'), f = p.IndexOf(SearchFilter.Mark); return (p[SearchTag.Length..q], f < 0 ? p[(q + 1)..] : p[(q + 1)..f]); }
    private bool InSearch => IsSearch(_tab.Current);
    /// Home and search results: not a real folder, so nothing can be pasted, created or dropped "here".
    private static bool IsVirtual(string? p) => IsPage(p) || IsSearch(p) || IsUsage(p) || Mtp.Is(p) || Places.Is(p);   // a phone is not a folder on disk either (its own code below handles paste and drop)

    private void NavigateTab(TabState tab, string path, bool push)
    {
        if (_ask != null && !string.Equals(path, tab.Current, StringComparison.OrdinalIgnoreCase)) PickChose(_askEscape, sure: true);   // an app's question is about the folder you were in: going elsewhere says no
        if (SidebarAlias(path) is { } alias) path = alias;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.TrimEnd('\\').IndexOf('\\', 2) < 0) path = Places.NetTag + path.TrimEnd('\\');   // \\NAME alone is a computer: its shares are listed, not opened as a folder
        if (!IsVirtual(path))
        {
            try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'))); } catch { if (tab == _tab) FlashAddressError(); return; }
            if (!Reach.Dir(path))
            {
                // a locked drive or a network folder that wants a password: ask, then open it (unless the tab has moved on)
                string? was = tab.Current; void Flash() { if (tab == _tab) FlashAddressError(); }
                if (Reach.Silent(path) || !SignIn.Offer(this, path, () => { if (tab.Current == was) NavigateTab(tab, path, push); }, Flash)) Flash();
                return;
            }
        }
        if (tab == _tab) KeepTypedName();
        if (push && tab.Current != null && !string.Equals(tab.Current, path, StringComparison.OrdinalIgnoreCase)) { tab.Back.Push(tab.Current); tab.Fwd.Clear(); }
        if (!IsUsage(path) && tab.Usage is { Done: false }) { tab.Usage.Stop(); tab.Usage = null; }   // leaving a count that is still running stops it
        _armed = new();
        tab.Current = path; tab.Filter = ""; tab.Kind = ""; tab.View = null; tab.Entries = null; tab.IconsRequested = false;
        tab.Title = IsPage(path) ? Pages[path].Title : Places.Is(path) ? Places.Title(path) : IsSearch(path) ? "Search: " + (SearchParts(path).Query is { Length: > 0 } sq ? sq : SearchFilter.Parse(path).Describe()) : IsUsage(path) ? "Disk space: " + UsageName(UsageDir(path)) : Mtp.Is(path) ? Mtp.Leaf(path) : Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } leaf ? leaf : path;
        string iconOf = IsSearch(path) ? SearchParts(path).Root : IsUsage(path) ? UsageDir(path) : path;
        tab.Glyph = IsPage(path) ? Pages[path].Glyph : Places.Is(path) ? Places.Glyph(path) : "\uE8B7";
        tab.Icon = null; if (!IsPage(path) && !Places.Is(path)) IconCache.PathIcon(iconOf, true, ic => { if (tab.Current == path) tab.Icon = ic; });
        LoadTab(tab);
        Shown(tab);
    }

    private void UpdateNavButtons()
    {
        BackBtn.IsEnabled = _tab.Back.Count > 0; ForwardBtn.IsEnabled = _tab.Fwd.Count > 0;
        UpBtn.IsEnabled = _tab.Current != null && (InUsage || Mtp.Is(_tab.Current) || Places.Parent(_tab.Current) != null || !IsVirtual(_tab.Current) && Directory.GetParent(_tab.Current) != null);
    }

    private void GoBack() { if (_tab.Back.Count == 0 || _tab.Current == null) return; _tab.Fwd.Push(_tab.Current); Navigate(_tab.Back.Pop(), push: false); }
    private void GoForward() { if (_tab.Fwd.Count == 0 || _tab.Current == null) return; _tab.Back.Push(_tab.Current); Navigate(_tab.Fwd.Pop(), push: false); }
    private void GoUp() { if (InUsage) { Navigate(Directory.GetParent(UsageDir(_tab.Current!)) is { } above ? UsageTag + above.FullName : ThisPcTag); return; } if (Mtp.Is(_tab.Current)) { Navigate(Mtp.Parent(_tab.Current!) ?? ThisPcTag); return; } if (Places.Parent(_tab.Current) is { } up) { Navigate(up); return; } if (_tab.Current != null && !IsVirtual(_tab.Current) && Directory.GetParent(_tab.Current) is { } parent) Navigate(parent.FullName); }

    private void Back_Click(object s, RoutedEventArgs e) => GoBack();
    private void Forward_Click(object s, RoutedEventArgs e) => GoForward();
    private void Up_Click(object s, RoutedEventArgs e) => GoUp();
    private void Refresh_Click(object s, RoutedEventArgs e) => ReloadActive();

    // ---------- keyboard ----------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0, ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool done = true;
        if (SplitOn && PeerList.IsKeyboardFocusWithin && TabMath.WorksOnPeer(key, ctrl, shift, alt)) WorkOnPeer();   // Delete, F2, Ctrl+C... on the other side: it becomes the side you work on, then the key does its usual job
        if (TabKey(key, ctrl, shift, alt)) { }   // Ctrl+\ split view, F6 other side, Ctrl+1..9, Ctrl+Page Up / Down, Ctrl+Shift+Page Up / Down (MainWindow.Split.cs)
        else if (alt && key == Key.Left) GoBack();
        else if (alt && key == Key.Right) GoForward();
        else if (alt && key == Key.Up) GoUp();
        else if (key == Key.Escape && CancelZip()) { }   // a compress or extract in progress: Esc stops it
        else if (key == Key.F5) ReloadActive();
        else if (alt && key == Key.P) SetPreview(!_previewOpen);
        else if ((ctrl && key == Key.L) || (key == Key.F4 && !alt) || (alt && key == Key.D)) EditAddress();
        else if ((ctrl && key == Key.E) || key == Key.F3) Search.Focus();
        else if (ctrl && shift && key == Key.C && Keyboard.FocusedElement is not TextBox) CopyPaths();
        else if (ctrl && key == Key.H) ToggleHidden();
        else if (ctrl && key == Key.OemComma) ShowSettings();
        else if (ctrl && key == Key.N && !shift) OpenNewWindow();
        else if (ctrl && shift && key == Key.S) SideBySide();   // was Ctrl+Shift+2, which is also Large icons: that view could never be picked from the keyboard
        else if (ctrl && !shift && key == Key.Z && Keyboard.FocusedElement is not TextBox) Undo();
        else if (ctrl && !alt && (shift ? key == Key.Z : key == Key.Y) && Keyboard.FocusedElement is not TextBox) Redo();
        else if (ctrl && key is Key.OemPlus or Key.Add) Zoom(1);
        else if (ctrl && key is Key.OemMinus or Key.Subtract) Zoom(-1);
        else if (ctrl && !shift && key is Key.D0 or Key.NumPad0) Zoom(0);
        else if (ctrl && shift && key is >= Key.D1 and <= Key.D7) { var v = Views[key - Key.D1]; SetViewMode(v.Mode, v.Size); }
        else if (ctrl && key == Key.F) Search.Focus();
        else if (ctrl && shift && key == Key.T) ReopenClosed();
        else if (ctrl && key == Key.T) NewTab(_tab.Current);
        else if (ctrl && key == Key.W) CloseTab(_tab);
        else if (ctrl && key == Key.Tab) Activate(_tabs[TabMath.Cycle(_tabs.IndexOf(_tab), shift ? -1 : 1, _tabs.Count)]);
        else if (Keyboard.FocusedElement is TextBox) done = false;   // typing in the address, filter or rename box: leave the keys alone
        else if (!List.IsKeyboardFocusWithin) done = false;
        else if (ctrl && key == Key.C) CopySelection(false);
        else if (ctrl && key == Key.X) CopySelection(true);
        else if (ctrl && key == Key.V) Paste(PasteTarget());
        else if (key == Key.Delete) DeleteSelection(shift);
        else if (key == Key.F2) RenameSelection();
        else if (key == Key.Space && !ctrl && !alt && !shift && Sel() is { Count: 1 } one && !Places.Is(_tab.Current)) QuickLook.Toggle(this, one[0], StepSelection, OpenFile);   // a big look without opening it
        else if (ctrl && shift && key == Key.N) NewItem(folder: true);
        else if (alt && key == Key.Enter) ShowProperties();
        else done = false;
        if (done) e.Handled = true;
    }

    // ---------- address bar and filter ----------

    private void Address_GotFocus(object s, KeyboardFocusChangedEventArgs e) => Address.SelectAll();

    /// The path bar is clickable crumbs (each with a ▸ that lists its sub-folders); Ctrl+L or a click on empty space swaps it for a text box.
    private void EditAddress() { Address.Text = _tab.Current ?? ""; Address.Visibility = Visibility.Visible; CrumbBar.Visibility = Visibility.Hidden; Address.Focus(); }
    private void Address_Lost(object s, KeyboardFocusChangedEventArgs e) { Address.Visibility = Visibility.Hidden; CrumbBar.Visibility = Visibility.Visible; Address.Text = _tab.Current ?? ""; }
    /// Tunnelling, so nothing inside the bar (touch panning of the scroll area, the blank end) can swallow the click: anything that is not a folder name or its arrow starts typing.
    private void CrumbBar_Down(object s, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != CrumbBar; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase) return;
        EditAddress(); e.Handled = true;
    }

    private void BuildCrumbs()
    {
        Crumbs.Children.Clear();
        if (_tab.Current is not { } p) return;
        if (IsPage(p)) { Crumbs.Children.Add(new Button { Content = Pages[p].Title, Style = (Style)FindResource("Crumb") }); return; }
        if (IsSearch(p))
        {
            var (sroot, q) = SearchParts(p); string leaf = Path.GetFileName(sroot.TrimEnd('\\')), where = sroot == ThisPcTag ? "this PC" : leaf.Length > 0 ? leaf : sroot;
            var back = new Button { Content = (q.Length > 0 ? "Search results for “" + q + "”" : "Search results: " + SearchFilter.Parse(p).Describe()) + " in " + where, Style = (Style)FindResource("Crumb"), ToolTip = "Back to " + sroot };
            back.Click += (_, _) => Navigate(sroot); Crumbs.Children.Add(back); return;
        }
        if (IsUsage(p))   // What's filling > C: > Users > ...
        {
            string full = UsageDir(p), drive = Path.GetPathRoot(full) ?? full, soFar = drive;
            var steps = new List<(string Name, string Path)> { (drive.TrimEnd('\\'), drive) };
            foreach (var seg in full[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries)) { soFar = Path.Combine(soFar, seg); steps.Add((seg, soFar)); }
            Crumbs.Children.Add(new Button { Content = "Disk space", Style = (Style)FindResource("Crumb"), IsHitTestVisible = false });
            foreach (var (name, path) in steps)
            {
                Crumbs.Children.Add(new Button { Content = "\uE76C", Style = (Style)FindResource("CrumbArrow"), IsHitTestVisible = false });
                var b = new Button { Content = name, Style = (Style)FindResource("Crumb"), ToolTip = path }; b.Click += (_, _) => Navigate(UsageTag + path); Crumbs.Children.Add(b);
            }
            Crumbs.Children.Add(new Border { Width = 64, Background = Brushes.Transparent }); Dispatcher.BeginInvoke(() => CrumbScroll.ScrollToRightEnd(), DispatcherPriority.Loaded); return;
        }
        if (Places.Is(p))   // Network > the computer, or the Recycle Bin
        {
            var crumbs = new List<(string Name, string Path)> { (Places.IsBin(p) ? "Recycle Bin" : "Network", Places.IsBin(p) ? Places.BinTag : Places.NetTag) };
            if (Places.IsNet(p) && p != Places.NetTag) crumbs.Add((Places.Title(p), p));
            foreach (var (name, path) in crumbs)
            {
                var b = new Button { Content = name, Style = (Style)FindResource("Crumb") }; b.Click += (_, _) => Navigate(path);
                Crumbs.Children.Add(b); Crumbs.Children.Add(new Button { Content = "\uE76C", Style = (Style)FindResource("CrumbArrow"), IsHitTestVisible = false });
            }
            Crumbs.Children.Add(new Border { Width = 64, Background = Brushes.Transparent }); return;
        }
        if (Mtp.Is(p))   // This PC > the phone > its folders
        {
            var crumbs = new List<(string Name, string Path)> { ("This PC", ThisPcTag) }; string at = Mtp.Tag;
            foreach (var seg in p[Mtp.Tag.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries)) { at += (at == Mtp.Tag ? "" : "\\") + seg; crumbs.Add((seg, at)); }
            foreach (var (name, path) in crumbs)
            {
                var b = new Button { Content = name, Style = (Style)FindResource("Crumb") }; b.Click += (_, _) => Navigate(path);
                Crumbs.Children.Add(b); Crumbs.Children.Add(new Button { Content = "", Style = (Style)FindResource("CrumbArrow"), IsHitTestVisible = false });
            }
            Crumbs.Children.Add(new Border { Width = 64, Background = Brushes.Transparent }); return;
        }
        string root = Path.GetPathRoot(p) ?? p, acc = root;
        var parts = new List<(string Name, string Path)> { (root.TrimEnd('\\'), root) };
        foreach (var seg in p.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries)) { acc = Path.Combine(acc, seg); parts.Add((seg, acc)); }
        foreach (var (name, path) in parts)
        {
            var b = new Button { Content = name, Style = (Style)FindResource("Crumb"), ToolTip = path };
            b.Click += (_, _) => Navigate(path);
            var a = new Button { Content = "", Style = (Style)FindResource("CrumbArrow"), ToolTip = "Folders inside " + name };
            a.Click += (_, _) => ShowSubfolders(a, path);
            Crumbs.Children.Add(b); Crumbs.Children.Add(a);
        }
        Crumbs.Children.Add(new Border { Width = 64, Background = Brushes.Transparent });   // always a blank end to click, even when the path fills the bar
        Dispatcher.BeginInvoke(() => CrumbScroll.ScrollToRightEnd(), DispatcherPriority.Loaded);
    }

    private async void ShowSubfolders(FrameworkElement anchor, string path)
    {
        bool hidden = _settings.ShowHidden;
        var listing = Task.Run(() =>   // off the window's thread: a disk that is asleep or gone can take 20 s to list
        {
            try
            {
                return new DirectoryInfo(path).EnumerateDirectories().Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 || hidden)
                    .Select(d => d.Name).OrderBy(n => n, Comparer<string>.Create(StrCmpLogicalW)).Take(300).ToList();
            }
            catch { return new List<string>(); }
        });
        ContextMenu Menu() => new() { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        ContextMenu? wait = null;
        if (await Task.WhenAny(listing, Task.Delay(150)) != listing)   // only a slow disk gets "Loading…": a quick one must not flash it
        {
            _lastMenu = wait = Menu(); wait.Items.Add(new MenuItem { Header = "Loading…", IsEnabled = false }); wait.IsOpen = true;
        }
        var dirs = await listing;
        if (wait != null) { if (!wait.IsOpen) return; wait.IsOpen = false; }   // dismissed meanwhile: nothing pops up later
        var m = Menu();   // built closed and opened once: filling a menu that is already open took seconds for 300 rows
        foreach (var n in dirs) { var mi = new MenuItem { Header = n.Replace("_", "__") }; string target = Path.Combine(path, n); mi.Click += (_, _) => Navigate(target); m.Items.Add(mi); }
        if (m.Items.Count == 0) m.Items.Add(new MenuItem { Header = "No folders", IsEnabled = false });
        _lastMenu = m; m.IsOpen = true;
    }

    // ---------- view menu: preview pane, hidden files, colour ----------

    private void ToggleHidden() { KeepTypedName(); _settings.ShowHidden = !_settings.ShowHidden; foreach (var t in _tabs) if (t.Current != null) LoadTab(t); Flash(_settings.ShowHidden ? "Showing hidden files" : "Hiding hidden files"); }

    private void SetTheme(string id)
    {
        Theme.Load(id); Theme.Apply(); ApplyChrome(); _settings.Theme = id; _settings.Save(); SharedTheme.Write(Theme.FullId);   // the whole suite follows
    }
    /// The suite's theme was changed in another Desk app: wear it too (Theme.Apply already ran for all windows).
    internal void ThemeChangedElsewhere(string id) { ApplyChrome(); _settings.Theme = id; _settings.Save(); }

    // ---------- view modes and zoom ----------

    private GridView _grid = null!; private ItemsPanelTemplate _rowsPanel = null!;
    private string _viewMode = "Details"; private int _iconSize = 96; private double _zoom = 1;
    private static readonly (string Label, string Mode, int Size, string Keys)[] Views =
    {
        ("Extra large icons", "Icons", 192, "Ctrl+Shift+1"), ("Large icons", "Icons", 96, "Ctrl+Shift+2"), ("Medium icons", "Icons", 64, "Ctrl+Shift+3"),
        ("Small icons", "Icons", 40, "Ctrl+Shift+4"), ("List", "List", 0, "Ctrl+Shift+5"), ("Details", "Details", 0, "Ctrl+Shift+6"), ("Tiles", "Tiles", 0, "Ctrl+Shift+7"),
    };

    /// Details = the columns; List = small icons in columns that scroll sideways; Tiles = picture + name, type, size; Icons = thumbnails of any size.
    private void SetViewMode(string mode, int iconSize = 0, bool zooming = false)
    {
        if (mode is not ("Details" or "List" or "Tiles" or "Icons")) mode = "Details";
        _viewMode = mode; if (iconSize > 0) _iconSize = iconSize;
        RememberView();
        List.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, mode == "List" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        List.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, mode == "List" ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        if (mode == "Details") { List.View = _grid; List.ItemsPanel = _rowsPanel; List.ItemTemplate = null; List.ClearValue(ItemsControl.ItemContainerStyleProperty); }
        else
        {
            List.View = null; List.ItemContainerStyle = (Style)FindResource("PlainItem");
            List.ItemsPanel = (ItemsPanelTemplate)FindResource(mode == "List" ? "WrapV" : "WrapH");
            List.ItemTemplate = (DataTemplate)FindResource(mode switch { "List" => "ListTpl", "Tiles" => "TileTpl", _ => "IconTpl" });
        }
        Resources["BadgePx"] = Math.Clamp(_iconSize / 5.0, 13, 34);
        Resources["IconPx"] = (double)_iconSize; Resources["IconCellW"] = (double)Math.Max(_iconSize + 30, 92);
        Resources["CellW"] = mode == "List" ? 270.0 : mode == "Tiles" ? 310.0 : (double)Math.Max(_iconSize + 30, 92) + 20; Resources["CellH"] = mode == "List" ? 34.0 : mode == "Tiles" ? 76.0 : _iconSize + 66.0;   // the equal cells of the virtual wrap panel
        ThumbsSoon();   // after the new layout exists: while zooming the pictures already there are just scaled; sharper ones are fetched once the zooming stops
    }

    private void RequestThumbs()
    {
        if (_tab?.Entries == null || _viewMode is "Details" or "List") return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; int want = _viewMode == "Tiles" ? 48 : _iconSize;
        // Only what has a slot (the screen and two lines either side) and as much again around it: every photo of a 900-photo folder at once held ~130 MB of pictures nobody was looking at.
        // (It used to guess the screen from the scroll bar; right after a view switch that guess said "everything" and asked for all 3,783 pictures, again and again.)
        if (List.Items.Groups != null) { GroupThumbs(Math.Min(256, (int)Math.Ceiling(want * dpi / 32.0) * 32)); return; }
        var shown = List.Items.OfType<FileEntry>().ToList(); int n = shown.Count;
        if (n == 0 || FindDesc<VirtualWrapPanel>(List) is not { LastIndex: >= 0 } vp) return;
        int first = vp.FirstIndex, count = vp.LastIndex - first + 1, from = Math.Max(0, first - count), to = Math.Min(n, vp.LastIndex + 1 + count);
        var keep = new HashSet<FileEntry>(shown.Skip(Math.Max(0, first - 2 * count)).Take(5 * count));
        foreach (var e in _tab.Entries) if (!keep.Contains(e)) e.DropThumb();
        Thumbs.Request(shown.GetRange(from, to - from), Math.Min(256, (int)Math.Ceiling(want * dpi / 32.0) * 32), first - from);
    }

    /// Grouped: each heading has its own panel holding all of its files, so the pictures asked for are those within a screen of what is visible.
    private void GroupThumbs(int px)
    {
        double h = List.ActualHeight; var seen = new List<FileEntry>(); var near = new List<FileEntry>();
        void Walk(DependencyObject d)
        {
            if (d is ListViewItem { IsVisible: true, DataContext: FileEntry e } row)
            {
                double y = row.TransformToAncestor(List).Transform(new Point()).Y;
                if (y + row.ActualHeight > 0 && y < h) seen.Add(e); else if (y > -h && y < 2 * h) near.Add(e);
                return;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(List); if (seen.Count == 0) return;
        seen.AddRange(near); var keep = seen.ToHashSet();
        foreach (var e in _tab.Entries!) if (!keep.Contains(e)) e.DropThumb();
        Thumbs.Request(seen, px);
    }

    private System.Windows.Threading.DispatcherTimer? _thumbScroll;
    private void ThumbsAfterScroll(object s, ScrollChangedEventArgs e) { if (e.VerticalChange != 0 || e.HorizontalChange != 0) ThumbsSoon(); }
    private void ThumbsSoon()
    {
        _thumbScroll ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _thumbScroll.Tick -= ThumbScrollTick; _thumbScroll.Tick += ThumbScrollTick; _thumbScroll.Stop(); _thumbScroll.Start();
    }
    private void ThumbScrollTick(object? s, EventArgs e) { _thumbScroll?.Stop(); RequestThumbs(); }

    /// Ctrl + wheel / Ctrl +/-: bigger or smaller icons in the icon view, the whole list scaled in the others; Ctrl+0 back to normal.
    /// Ctrl + wheel / Ctrl +/- walk the views like File Explorer: Details, List, then icons from small (32) to extra large (256); Ctrl+0 = Details.
    private void Zoom(int dir)
    {
        int step = _viewMode switch { "Details" => 0, "List" or "Tiles" => 1, _ => 2 + (Math.Clamp(_iconSize, 32, 256) - 32) / 16 };
        step = dir == 0 ? 0 : Math.Clamp(step + dir, 0, 2 + (256 - 32) / 16);
        if (step == 0) SetViewMode("Details"); else if (step == 1) SetViewMode("List"); else SetViewMode("Icons", 32 + (step - 2) * 16, zooming: true);
        Flash(step == 0 ? "Details" : step == 1 ? "List" : $"Icons · {_iconSize} px");
    }

    private void ApplyZoom()
    {
        List.LayoutTransform = _zoom == 1 ? Transform.Identity : new ScaleTransform(_zoom, _zoom);
        TextOptions.SetTextFormattingMode(List, _zoom == 1 ? TextFormattingMode.Display : TextFormattingMode.Ideal);   // Display text goes blurry when scaled
        _settings.Zoom = _zoom;
    }

    private int _zoomAcc;
    private void List_Wheel(object s, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { _zoomAcc = Math.Sign(_zoomAcc) == Math.Sign(e.Delta) ? _zoomAcc + e.Delta : e.Delta; while (Math.Abs(_zoomAcc) >= 120) { Zoom(_zoomAcc > 0 ? 1 : -1); _zoomAcc -= 120 * Math.Sign(_zoomAcc); } e.Handled = true; }   // a touchpad pinch sends many small messages: a step per 120, like a wheel notch
        else if (_viewMode == "List" && FindScroll(List) is { } sv) { sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * Wheel.Speed); e.Handled = true; }   // the list view scrolls sideways, like File Explorer's
        else if (FindScroll(List) is { } vs && vs.ScrollableHeight > 0) { Wheel.Scroll(vs, e.Delta); e.Handled = true; }   // by the wheel's own movement, not a whole notch per touchpad message
    }

    private static ScrollViewer? FindScroll(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var c = VisualTreeHelper.GetChild(d, i); if (c is ScrollViewer sv) return sv; if (FindScroll(c) is { } r) return r; }
        return null;
    }

    // ---------- command bar ----------

    private Button _new = null!, _cut = null!, _copy = null!, _paste = null!, _rename = null!, _share = null!, _delete = null!;
    private const string Check = "";

    private Button Cmd(string glyph, string label, string tip, Action<Button> click, bool chevron = false)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var g = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        g.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); sp.Children.Add(g);
        if (label.Length > 0) sp.Children.Add(new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (chevron) { var c = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9, Margin = new Thickness(7, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center }; c.SetResourceReference(TextBlock.ForegroundProperty, "FgDim"); sp.Children.Add(c); }
        var b = new Button { Content = sp, Style = (Style)FindResource("Cmd"), ToolTip = tip, Margin = new Thickness(0, 0, 2, 0) };
        b.Click += (_, _) => click(b); return b;
    }

    private Border CmdLine() { var l = new Border { Width = 1, Height = 24, Margin = new Thickness(8, 0, 8, 0) }; l.SetResourceReference(Border.BackgroundProperty, "CardLine"); return l; }

    private ContextMenu DropDown(FrameworkElement anchor) => new() { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

    private void BuildCommandBar()
    {
        var c = CmdBar.Children;
        c.Add(_new = Cmd("", "New", "New folder or file", b => { var m = DropDown(b); AddNewItems(m.Items); m.IsOpen = true; }, chevron: true));
        c.Add(CmdLine());
        c.Add(_cut = Cmd("", "", "Cut (Ctrl+X)", _ => CopySelection(true)));
        c.Add(_copy = Cmd("", "", "Copy (Ctrl+C)", _ => CopySelection(false)));
        c.Add(_paste = Cmd("", "", "Paste (Ctrl+V)", _ => Paste(PasteTarget())));
        c.Add(_rename = Cmd("", "", "Rename (F2)", _ => RenameSelection()));
        c.Add(_share = Cmd("", "", "Share", _ => ShareSelection()));
        c.Add(_delete = Cmd("", "", "Delete (Del)", _ => DeleteSelection(false)));
        c.Add(CmdLine());
        c.Add(Cmd("", "Sort", "Sort by", ShowSortMenu, chevron: true));
        c.Add(Cmd("", "View", "Preview pane, hidden files, colour", ShowViewMenu, chevron: true));
        c.Add(Cmd("", "Filter", "Show only some kinds of item", ShowFilterMenu, chevron: true));
        c.Add(CmdLine());
        c.Add(Cmd("", "", "More", ShowMoreMenu));
    }

    /// Greys out what can't be used right now, like File Explorer's command bar.
    private void UpdateCommands()
    {
        if (_cut == null || _tab == null) return;
        int n = List.SelectedItems.Count; bool items = !InHome && !Places.Is(_tab.Current), here = !IsVirtual(_tab.Current);   // search results are real files; Home's pins are better left alone
        _cut.IsEnabled = _copy.IsEnabled = _share.IsEnabled = n > 0 && items; _delete.IsEnabled = n > 0 && (items || InBin);
        _rename.IsEnabled = n == 1 && items; _new.IsEnabled = here || PhoneFolder(_tab.Current);
        _paste.IsEnabled = here && ShellOps.ReadClipboard() != null;
    }

    private void ShowSortMenu(FrameworkElement anchor)
    {
        var m = DropDown(anchor);
        AddSortItems(m.Items);
        _lastMenu = m; m.IsOpen = true;
    }

    private void ShowViewMenu(FrameworkElement anchor)
    {
        var m = DropDown(anchor);
        AddViewModeItems(m.Items);
        var group = MI("Group by", "", () => { }); AddGroupItems(group.Items); m.Items.Add(group);
        m.Items.Add(new Separator());
        m.Items.Add(MI("Preview pane", _previewOpen ? Check : "", () => SetPreview(!_previewOpen), "Alt+P"));
        if (_pick == null) m.Items.Add(MI("Split view", SplitOn ? Check : "", ToggleSplit, "Ctrl+\\"));   // two folders in this window (MainWindow.Split.cs)
        m.Items.Add(MI("Hidden items", _settings.ShowHidden ? Check : "", ToggleHidden, "Ctrl+H"));
        m.Items.Add(MI("Tick boxes", _settings.TickBoxes ? Check : "", ToggleTickBoxes));
        m.Items.Add(MI("OneDrive marks", _settings.CloudMarks ? Check : "", ToggleCloudMarks));
        m.Items.Add(new Separator());
        var color = MI("Color", "", () => { });
        foreach (var t in Theme.All) { var id = t.Id; color.Items.Add(MI(t.Name, t.Id == Theme.Current.Id ? Check : "", () => SetTheme(id))); }
        AddColourExtras(color.Items);
        m.Items.Add(color);
        _lastMenu = m; m.IsOpen = true;
    }

    private void ShowFilterMenu(FrameworkElement anchor)
    {
        var m = DropDown(anchor);
        foreach (var k in new[] { "", "Folders", "Files" }.Concat(Kinds.Keys))
        {
            var kind = k; m.Items.Add(MI(k.Length == 0 ? "Everything" : k, _tab.Kind == k ? Check : "", () => { _tab.Kind = kind; ApplyFilter(_tab); UpdateStatus(); }));
            if (k.Length == 0 || k == "Files") m.Items.Add(new Separator());
        }
        _lastMenu = m; m.IsOpen = true;
    }

    private void ShowMoreMenu(FrameworkElement anchor)
    {
        var m = DropDown(anchor);
        m.Items.Add(MI("Select all", "", () => List.SelectAll(), "Ctrl+A"));
        m.Items.Add(MI("Select none", "", () => List.UnselectAll()));
        m.Items.Add(MI("Invert selection", "", InvertSelection));
        m.Items.Add(new Separator());
        m.Items.Add(MI("Copy path", "", () => { var p = Sel().Select(x => "\"" + x.FullPath + "\"").ToList(); if (p.Count == 0 && !InHome) p.Add("\"" + HereFolder + "\""); try { Clipboard.SetText(string.Join("\r\n", p)); } catch { } }));
        m.Items.Add(MI("Open in new tab", "", () => NewTab(_tab.Current)));
        m.Items.Add(MI("Properties", "", ShowProperties, "Alt+Enter", enabled: !InHome || Sel().Count > 0));
        m.Items.Add(new Separator());
        if (Updater.Newer) m.Items.Add(MI("Update DeskDrawer now", "", UpdateNow, bold: true));
        m.Items.Add(MI("Settings", "", ShowSettings, "Ctrl+,"));   // the switches that used to sit here are in the Settings window now, each with a line saying what it does
        _lastMenu = m; m.IsOpen = true;
    }

    // ---------- updates (Updater.cs) ----------
    private bool _userCheck;

    private void ShowUpdate()
    {
        UpdateLink.Visibility = Updater.Newer || Updater.Busy && Updater.Status != "Checking…" ? Visibility.Visible : Visibility.Collapsed;
        UpdateLink.Text = Updater.Busy ? Updater.Status : "A new version is available · Update now";
        if (_userCheck && !Updater.Busy) { _userCheck = false; Flash(Updater.Status); }
    }

    private void UpdateLink_Click(object sender, MouseButtonEventArgs e) => UpdateNow();

    private async void UpdateNow()
    {
        if (await Updater.UpdateNowAsync()) App.QuitWhenIdle();   // the setup that just started replaces this copy and opens the new one
    }

    /// Windows' own share sheet, reached through the item's shell menu (its last "Share" entry; OneDrive adds a first one of its own).
    private async void ShareSelection()
    {
        var paths = Sel().Select(x => x.FullPath).ToList(); if (paths.Count == 0) return;
        // The menu loads every add-in, and a hung one (Google Drive's) froze the window here: so it is first built on the menu thread, which can be left waiting.
        var probe = ShellMenu.OpenAsync(Hwnd, paths, false);
        if (await Task.WhenAny(probe, Task.Delay(300)) != probe) Flash("Share…");
        if (await Task.WhenAny(probe, Task.Delay(5000)) != probe)
        {
            Flash("Can't share: an add-in in Windows' menu isn't responding"); ShellMenu.Abandon();
            _ = probe.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); });
            return;
        }
        try { (await probe)?.Dispose(); } catch { }   // only asked whether it answers: the Share sheet is opened from the window's own thread, as before
        var session = ShellMenu.Open(Hwnd, paths, false); if (session == null) { Flash("Can't share this"); return; }
        uint? id = null;
        void Walk(List<ShellMenu.ShellEntry> list) { foreach (var e in list) { if (!e.Separator && string.Equals(e.Text, "Share", StringComparison.OrdinalIgnoreCase)) id = e.Id; if (e.Children != null) Walk(e.Children); } }
        Walk(session.Items);
        var at = PointToScreen(new Point(ActualWidth / 2, ActualHeight / 2));
        try { if (id is { } i) session.Invoke(i, (int)at.X, (int)at.Y); else Flash("Sharing isn't available for this"); }
        catch (Exception ex) { JobWindow.Warn(this, ex.Message); }
        finally { Dispatcher.BeginInvoke(() => session.Dispose(), DispatcherPriority.Background); }
    }

    private void Address_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Navigate(Address.Text); List.Focus(); e.Handled = true; }
        else if (e.Key == Key.Escape) { Address.Text = _tab.Current ?? ""; List.Focus(); e.Handled = true; }
    }

    private void FlashAddressError()
    {
        Address.SetResourceReference(ForegroundProperty, "Error");
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        t.Tick += (_, _) => { t.Stop(); Address.SetResourceReference(ForegroundProperty, "Fg"); };
        t.Start();
    }

    private void Search_Changed(object s, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_binding) return;
        UpdateFilterBar();
        if (_tab.Searching && InSearch && SearchFilter.Parse(_tab.Current!).Any) _tab.SearchStop?.Cancel();   // a new keystroke: stop reading the disk for the old question
        _tab.Filter = Search.Text.Trim();   // kept even with no list yet: the list arriving used to wipe the box
        if (_tab.View == null) return;
        ApplyFilter(_tab);
        UpdateStatus();
    }

    private static readonly Dictionary<string, string[]> Kinds = new()
    {
        ["Pictures"] = new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".svg", ".ico", ".raw" },
        ["Videos"] = new[] { ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v" },
        ["Music"] = new[] { ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".wma" },
        ["Documents"] = new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".odt", ".csv" },
        ["Archives"] = new[] { ".zip", ".7z", ".rar", ".tar", ".gz" },
    };

    /// The name typed in the filter box and the Filter menu's kind, together.
    private static void ApplyFilter(TabState t)
    {
        if (t.View == null) return;
        string q = t.Filter, k = t.Kind; var shows = t.Shows;
        t.View.Filter = q.Length == 0 && k.Length == 0 && shows == null ? null : o =>
        {
            var e = (FileEntry)o;
            if (shows != null && !shows(e)) return false;
            if (q.Length > 0 && !e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return false;
            return k switch { "" => true, "Folders" => e.IsDir, "Files" => !e.IsDir, _ => !e.IsDir && Kinds[k].Contains(e.Ext) };
        };
    }

    // ---------- folder contents ----------

    private static int Compare(FileEntry a, FileEntry b) => a.IsDir != b.IsDir ? (a.IsDir ? -1 : 1) : StrCmpLogicalW(a.Name, b.Name);

    private void LoadTab(TabState tab)
    {
        tab.Cts?.Cancel(); var cts = tab.Cts = new CancellationTokenSource(); tab.Loading = true; tab.Searching = false; tab.Error = null;
        string path = tab.Current!; bool showHidden = _settings.ShowHidden;
        if (path is RecentTag or ThisPcTag) { Done(new List<FileEntry>(), null); return; }   // these pages build their own content
        if (path == HomeTag || path == QuickTag) { Pinned.Read(pins => Task.Run(() => { var rows = PinRows(pins); Dispatcher.BeginInvoke(() => Done(rows, null)); })); return; }
        if (IsSearch(path)) { RunSearch(tab, path, showHidden, cts, Done); return; }
        if (IsUsage(path)) { LoadUsage(tab, path, cts, Done); return; }   // MainWindow.Usage.cs
        if (Places.Is(path)) { LoadPlace(path, cts, Done); return; }   // the Recycle Bin and the Network (MainWindow.Places.cs)
        if (Mtp.Is(path))   // a phone: its own folder reader, and it may take a few seconds
        {
            Task.Run(() =>
            {
                var list = new List<FileEntry>(); string? error = null;
                try { list = PhoneRows(path, showHidden); }
                catch (Exception ex) { error = ex.Message; }
                if (cts.IsCancellationRequested) return;
                Dispatcher.BeginInvoke(() => Done(list, error));
            });
            return;
        }
        Task.Run(() =>
        {
            var list = new List<FileEntry>(); string? error = null;
            try
            {
                foreach (var fi in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    if (cts.IsCancellationRequested) return;
                    if (!showHidden && (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;   // like File Explorer's default
                    list.Add(new FileEntry(fi));
                }
                list.Sort(Compare);
            }
            catch (UnauthorizedAccessException) { error = "You don't have permission to open this folder."; }
            catch (Exception ex) { error = ex.Message; }
            if (cts.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() => Done(list, error));
        });

        void Done(List<FileEntry> list, string? error)
        {
            if (cts.IsCancellationRequested) return;
            tab.Loading = false; tab.Error = error; tab.Entries = list; tab.IconsRequested = false; if (list != null) ShellMenu.Prefetch(list.Where(x => !x.IsDir).Select(x => x.Name));
            if (_cutPaths.Count > 0) foreach (var en in list) en.IsCut = _cutPaths.Contains(en.FullPath);
            var v = new ListCollectionView(list); tab.View = v; ApplyGrouping(tab); ApplyFilter(tab);
            Shown(tab);   // this side, or the other side of a split
            if (!IsVirtual(path))   // Home holds whole drives and OneDrive, search results come from everywhere: too much to add up
                FolderSizes.Start(list, cts.Token, () => { if (_sortKey == "Size" && tab.View != null) ApplySort(tab.View); if (tab == _tab) UpdateSelectionStatus(); });
        }
    }

    /// Home's rows for the pinned folders, one task each so a disk that does not answer only holds up its own: after waitMs it gets a plain row made without asking the disk.
    internal static List<FileEntry> PinRows(IReadOnlyList<(string Name, string Path)> pins, Func<string, FileEntry>? read = null, int waitMs = 2500)
    {
        read ??= p => { var d = new DirectoryInfo(p); return d.Exists ? new FileEntry(d) : throw new DirectoryNotFoundException(p); };
        var tasks = pins.Select(p => Task.Factory.StartNew(() => read(p.Path), TaskCreationOptions.LongRunning)).ToArray();
        try { Task.WaitAll(tasks, waitMs); } catch (AggregateException) { }
        return pins.Select((p, i) => tasks[i].IsCompletedSuccessfully ? tasks[i].Result
            : new FileEntry(p.Path, Path.GetFileName(p.Path.TrimEnd('\\')) is { Length: > 0 } n ? n : p.Path, true, 0, DateTime.MinValue, false)).ToList();
    }

    /// Re-reads the open folder and keeps what was selected.
    private void ReloadActive()
    {
        if (Places.IsNet(_tab?.Current)) Places.ForgetNetwork();
        if (IsUsage(_tab?.Current)) { _tab!.Usage?.Stop(); _tab.Usage = null; }   // F5: count again
        if (_tab.Current == null || (_tab.Entries?.Any(x => x.IsRenaming) ?? false)) return;
        foreach (var x in List.SelectedItems.Cast<FileEntry>()) _tab.SelectAfterLoad.Add(x.FullPath);
        LoadTab(_tab);
    }

    // ---------- keeping the open folder current ----------
    // Windows tells us when something in the open folder changes. The folder is then read again in the background and the differences are merged into the list that is
    // already showing: rows that are still there keep their place, icon, thumbnail, folder size and selection, and the scroll position does not move. (It used to throw the
    // whole list away and build a new one 350 ms after EVERY change: in Downloads, during a download, that was several rebuilds a second.)

    private bool _refreshing, _refreshAgain; private long _lastRefresh;

    /// A change was reported: look soon, but during a storm of changes (a download writing its file) at most about once a second.
    private void FolderChanged()
    {
        if (_reload.IsEnabled) return;
        long since = Environment.TickCount64 - _lastRefresh;
        _reload.Interval = TimeSpan.FromMilliseconds(since >= 1000 ? 350 : 1000 - since + 50); _reload.Start();
    }

    private void ResetWatcher()
    {
        var old = _watch; _watch = null; old?.Dispose();
        string? path = _tab.Current; if (IsUsage(path)) WatchForRemoval(UsageDir(path!));   // ejected from outside: the disk view is left like a folder
        if (path == null || IsVirtual(path)) return;
        try
        {
            // NOT checked with Directory.Exists first: on a network drive that has gone away that call blocks the window for many seconds. A folder that is not there throws here instead, at once.
            var w = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | (Cloud.InRoot(path) ? NotifyFilters.Attributes : 0), InternalBufferSize = 64 * 1024 };
            FileSystemEventHandler h = (_, _) => Dispatcher.BeginInvoke(FolderChanged);
            w.Created += h; w.Deleted += h; w.Changed += h; w.Renamed += (_, _) => Dispatcher.BeginInvoke(FolderChanged);
            // Windows dropped changes (too many at once) or lost the folder (a drive unplugged, a share gone): the list may be out of date, so read it again and watch afresh.
            // Without this the folder silently stopped updating.
            w.Error += (_, _) => Dispatcher.BeginInvoke(() => { if (_watch == w) { ResetWatcher(); FolderChanged(); } });
            w.EnableRaisingEvents = true; _watch = w; WatchForRemoval(path);
        }
        catch { }
    }

    /// Reads the open folder again and merges what changed into the list on screen.
    private void RefreshActive()
    {
        var tab = _tab; string? path = tab.Current;
        if (path == null || IsVirtual(path) || tab.Loading || tab.Entries == null || tab.View == null) return;
        if (tab.Entries.Any(x => x.IsRenaming) || _mqActive) { _reload.Interval = TimeSpan.FromMilliseconds(700); _reload.Start(); return; }   // not under a rename or a selection box: afterwards
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true; _lastRefresh = Environment.TickCount64; bool showHidden = _settings.ShowHidden; var cts = tab.Cts;
        Task.Run(() =>
        {
            var fresh = new List<FileEntry>();
            try { foreach (var fi in new DirectoryInfo(path).EnumerateFileSystemInfos()) { if (!showHidden && (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue; fresh.Add(new FileEntry(fi)); } }
            catch { fresh = null!; }
            Dispatcher.BeginInvoke(() =>
            {
                _refreshing = false;
                bool same = tab.Cts == cts && cts is { IsCancellationRequested: false } && tab.Current == path && !tab.Loading && tab.Entries != null && tab.View != null;
                if (same && fresh == null) LoadTab(tab);   // the folder can't be read any more (deleted, unplugged): the full load says why
                else if (same) MergeListing(tab, fresh!);
                if (_refreshAgain) { _refreshAgain = false; FolderChanged(); }
            });
        });
    }

    /// Makes tab.Entries equal to the fresh listing while keeping every FileEntry object that is still valid. Returns what it did, for the test.
    internal (int Added, int Removed, int Changed) MergeListing(TabState tab, List<FileEntry> fresh)
    {
        var entries = tab.Entries!; var old = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase); foreach (var e in entries) old[e.FullPath] = e;
        var next = new List<FileEntry>(fresh.Count); var added = new List<FileEntry>(); var touched = new HashSet<FileEntry>(); int changed = 0;
        foreach (var f in fresh)
        {
            // the same item = same path, same kind, same spelling (a rename that only changes capitals is a new row)
            if (old.TryGetValue(f.FullPath, out var o) && o.IsDir == f.IsDir && o.Name == f.Name && o.FullPath == f.FullPath) { old.Remove(f.FullPath); if (o.Update(f)) { changed++; touched.Add(o); } next.Add(o); }
            else { next.Add(f); added.Add(f); }
        }
        int removed = old.Count;
        var isNew = added.ToHashSet(); DeskDrawer.Cloud.Refine(next.Where(e => !isNew.Contains(e) && (e.IsDir || touched.Contains(e) || e.Cloud != e.BaseCloud || e.Cloud >= CloudMark.Syncing)).ToList());   // sync states and folders change without the attributes saying so
        if (added.Count == 0 && removed == 0 && changed == 0 && tab.SelectAfterLoad.Count == 0) return (0, 0, 0);
        bool structure = added.Count > 0 || removed > 0;
        if (structure) { entries.Clear(); entries.AddRange(next); }
        if (_cutPaths.Count > 0) foreach (var en in added) en.IsCut = _cutPaths.Contains(en.FullPath);
        if (_groupBy.Length > 0) foreach (var en in entries) (en.Group, en.GroupRank) = GroupOf(en, _groupBy);
        // A new or removed row, or (when the list is sorted or grouped by something that changed) a row that must move: the view re-sorts. Rows keep their objects, so the
        // selection and the scroll position stay. A change that only alters a cell (a growing download, sorted by name) needs no re-sort at all: the cell updates itself.
        if (structure || (changed > 0 && (_sortKey is "Size" or "Modified" || _groupBy.Length > 0))) tab.View!.Refresh();
        if (added.Count > 0) IconCache.Request(added);
        var dirs = added.Where(x => x.IsDir).Concat(touched.Where(x => x.IsDir)).ToList();
        if (dirs.Count > 0 && !IsVirtual(tab.Current)) FolderSizes.Start(dirs, tab.Cts!.Token, () => { if (_sortKey == "Size" && tab.View != null) ApplySort(tab.View); if (tab == _tab) UpdateSelectionStatus(); }, recount: true);
        if (tab != _tab) return (added.Count, removed, changed);
        if (tab.SelectAfterLoad.Count > 0)   // what a paste, a new folder or an undo just made: selected once it shows up
        {
            var want = entries.Where(en => tab.SelectAfterLoad.Contains(en.FullPath)).ToList();
            if (want.Count > 0) { SetSelected(List, want); List.ScrollIntoView(want[0]); }
            tab.SelectAfterLoad.Clear();   // one chance, as in BindTab: a name that never arrives must not select some later file
        }
        if (changed > 0) ThumbsSoon();   // a rewritten picture (new rows are asked for when the list changes)
        Message.Visibility = Visibility.Collapsed;
        if (tab.Error == null && entries.Count == 0) { Message.Text = "This folder is empty"; Message.Visibility = Visibility.Visible; }
        UpdateStatus(); UpdateSelectionStatus(); PreviewSoon();
        return (added.Count, removed, changed);
    }

    private void UpdateStatus()
    {
        if (Environment.TickCount64 < _flashUntil) return;   // a message ("Moved to the Recycle Bin") stays up for its three seconds, even if the folder reloads meanwhile
        int n = _tab.View?.Count ?? 0;
        Status.Text = n == 1 ? "1 item" : $"{n:N0} items";
    }

    private long _flashUntil; private DispatcherTimer? _flashTimer;
    private void Flash(string text)
    {
        Status.Text = text; _flashUntil = Environment.TickCount64 + 2900;
        if (_flashTimer == null) { _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; _flashTimer.Tick += (_, _) => { _flashTimer.Stop(); _flashUntil = 0; UpdateStatus(); }; }
        _flashTimer.Stop(); _flashTimer.Start();
    }

    // ---------- preview pane ----------

    private void SetPreview(bool open)
    {
        _previewOpen = open;
        PreviewCol.Width = open ? new GridLength(_settings.PreviewWidth) : new GridLength(0); PreviewSplitCol.Width = open ? new GridLength(6) : new GridLength(0);
        Preview.Visibility = PreviewSplit.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) PreviewSoon();
    }

    private void PreviewSoon() { if (!_previewOpen) return; _previewTimer.Stop(); _previewTimer.Start(); }   // arrow-keying through a folder must not start a thumbnail for every row
    private void UpdatePreview() { if (_previewOpen && _tab != null) Preview.Show(Sel(), InHome ? Pages[_tab.Current!].Title : InSearch ? "Search results" : InUsage ? UsageDir(_tab.Current!) : _tab.Current, _tab.View?.Count ?? 0); }

    // ---------- sorting (click a column header) ----------

    private sealed class EntryComparer : System.Collections.IComparer
    {
        private readonly string _key; private readonly bool _asc;
        private readonly bool _grouped;
        private readonly bool _relevance;
        public EntryComparer(string key, bool asc, bool grouped, bool relevance = false) { _key = key; _asc = asc; _grouped = grouped; _relevance = relevance; }
        public int Compare(object? x, object? y)
        {
            var a = (FileEntry)x!; var b = (FileEntry)y!;
            if (_relevance) { int r = b.Score.CompareTo(a.Score); return r != 0 ? r : StrCmpLogicalW(a.Name, b.Name); }   // search results: best match first
            if (_grouped && (a.GroupRank != b.GroupRank || a.Group != b.Group)) return a.GroupRank != b.GroupRank ? a.GroupRank.CompareTo(b.GroupRank) : string.Compare(a.Group, b.Group, StringComparison.CurrentCultureIgnoreCase);   // headings in order
            if (a.IsDir != b.IsDir && !(_grouped && _key == "Date modified")) return a.IsDir ? -1 : 1;   // folders on top, except in date groups (File Explorer mixes them in by date there)
            int c = _key switch
            {
                "Date modified" => a.Modified.CompareTo(b.Modified),
                "Type" => string.Compare(a.TypeText, b.TypeText, StringComparison.OrdinalIgnoreCase),
                "Size" => a.Size.CompareTo(b.Size),
                _ => StrCmpLogicalW(a.Name, b.Name),
            };
            if (!_asc) c = -c;
            return c != 0 ? c : StrCmpLogicalW(a.Name, b.Name);
        }
    }

    private void ApplySort(ListCollectionView v, bool relevance = false) => v.CustomSort = new EntryComparer(_sortKey, _sortAsc, _groupBy.Length > 0 && !relevance, relevance);

    private void Header_Click(object s, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } col, Role: not GridViewColumnHeaderRole.Padding }) return;
        int i = _grid.Columns.IndexOf(col); if (i < 0 || i >= ColumnNames.Length) return;
        SetSort(ColumnNames[i], _sortKey == ColumnNames[i] ? !_sortAsc : true);
    }

    private void SetSort(string key, bool asc)
    {
        _sortKey = key; _sortAsc = asc; _tab.ByRelevance = false;
        UpdateSortHeaders(); if (_tab.View != null) ApplyGrouping(_tab);   // this folder only: each folder keeps its own order
        RememberView();
    }

    private void UpdateSortHeaders()
    {
        var cols = _grid.Columns;
        for (int i = 0; i < cols.Count && i < ColumnNames.Length; i++)
        {
            if (ColumnNames[i] != _sortKey || (_tab != null && _tab.ByRelevance && (IsSearch(_tab.Current) || IsUsage(_tab.Current)))) { cols[i].Header = ColumnNames[i]; continue; }   // search results: best match first, no arrow
            var sp = new StackPanel { Orientation = Orientation.Horizontal };   // a small chevron, not a full-size triangle
            sp.Children.Add(new TextBlock { Text = ColumnNames[i] });
            var arrow = new TextBlock { Text = _sortAsc ? "" : "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "FgDim"); sp.Children.Add(arrow);
            cols[i].Header = sp;
        }
    }

    private void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_mqActive) return;   // the selection box updates the status once per step, not once per item
        PreviewSoon(); UpdateCommands(); UpdateSelectionStatus(); if (_pick != null) PickSelection();
    }

    private void UpdateSelectionStatus()
    {
        var sel = Sel();
        if (sel.Count == 0) { SelectionStatus.Text = ""; return; }
        long bytes = sel.Sum(x => x.Size);   // folders count once their size is known
        SelectionStatus.Text = (sel.Count == 1 && IsVirtual(_tab.Current) ? sel[0].Folder + "   " : "") + $"{sel.Count:N0} selected" + (bytes > 0 ? "   " + FileEntry.FormatSize(bytes) : "");   // in search results, where the one item lives
    }

    private List<FileEntry> Sel() => List.SelectedItems.Cast<FileEntry>().ToList();

    /// Selects these and nothing else, as one change. Adding them one at a time raised SelectionChanged for each (reading the clipboard and adding up
    /// every size): F5 with 4,000 files selected froze the window for 40 s.
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "SetSelectedItems")]
    private static extern bool SetSelected(ListBox list, System.Collections.IEnumerable items);

    private void InvertSelection() { var keep = Sel().ToHashSet(); SetSelected(List, List.Items.Cast<FileEntry>().Where(x => !keep.Contains(x)).ToList()); }
    private FileEntry? StepSelection(int n)   // quick look's arrows: the next or previous item becomes the selection
    {
        int i = List.SelectedIndex + n; if (i < 0 || i >= List.Items.Count) return null;
        List.SelectedIndex = i; var e = List.Items[i] as FileEntry; if (e != null) List.ScrollIntoView(e); return e;
    }

    private static DependencyObject? AsVisual(DependencyObject? d) { while (d != null && d is not Visual && d is not System.Windows.Media.Media3D.Visual3D) d = LogicalTreeHelper.GetParent(d); return d; }

    private FileEntry? EntryUnder(object? src) =>
        AsVisual(src as DependencyObject) is { } d && ItemsControl.ContainerFromElement(List, d) is ListViewItem lvi ? lvi.Content as FileEntry : null;

    // ---------- opening ----------

    private void List_DoubleClick(object s, MouseButtonEventArgs e) { DisarmRename(); if (!OnTick(e.OriginalSource) && e.ChangedButton == MouseButton.Left && EntryUnder(e.OriginalSource) != null) OpenSelected(); }

    private void List_KeyDown(object s, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Alt) == 0) { OpenSelected(fromKey: true); e.Handled = true; }
        else if (e.Key == Key.Back) { GoUp(); e.Handled = true; }
        else if (e.Key == Key.Escape && InSearch) { Navigate(SearchParts(_tab.Current!).Root); e.Handled = true; }   // out of the results, back to the folder you searched from
    }

    // ---------- click a selected name to rename it (File Explorer's slow double click) ----------

    private FileEntry? _renameArm; private DispatcherTimer? _renameTimer;
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();

    private void DisarmRename() { _renameArm = null; _renameTimer?.Stop(); }

    /// Called on a left-button press: arms the rename only for a plain click on the name of the one item that was already selected.
    private void ArmRename(MouseButtonEventArgs e, FileEntry? en)
    {
        DisarmRename();
        if (en == null || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None || InHome || List.SelectedItems.Count != 1 || List.SelectedItems[0] != en) return;
        if (e.OriginalSource is TextBlock { Text: var t } && t == en.Name) _renameArm = en;
    }

    /// Called on release: if it was a click (no drag) and no second click follows within the double-click time, the name turns into a text box.
    private void StartRenameTimer(FileEntry? at)
    {
        if (_renameArm == null || at != _renameArm) { _renameArm = null; return; }
        _renameTimer ??= new DispatcherTimer();
        _renameTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime() + 60);
        _renameTimer.Tick -= RenameTimerTick; _renameTimer.Tick += RenameTimerTick; _renameTimer.Stop(); _renameTimer.Start();
    }

    private void RenameTimerTick(object? s, EventArgs e)
    {
        _renameTimer!.Stop(); var en = _renameArm; _renameArm = null;
        if (en != null && List.SelectedItems.Count == 1 && List.SelectedItems[0] == en && !en.IsRenaming && _tab.Entries?.Contains(en) == true) BeginRename(en);
    }

    private void OpenSelected() => OpenSelected(false);
    private void OpenSelected(bool fromKey)
    {
        var sel = Sel(); if (sel.Count == 0) return;
        if (InBin) { Flash("Restore it first to open it"); return; }
        if (sel[0].IsDir && _pick != null && _pickFolder && fromKey && sel.Count == 1) { PickDone(new List<string> { sel[0].FullPath }); return; }   // a folder picker: Enter on the selected folder chooses it (a double click still goes into it)
        if (sel[0].IsDir) { Navigate(Deeper(_tab.Current, sel[0].FullPath)); return; }   // in the disk-space list, opening goes deeper
        if (sel.Count == 1 && FolderBehind(sel[0].FullPath) is { } linked) { Navigate(linked); return; }   // a shortcut to a folder opens here, in the picker too
        if (_pick != null) { PickDone(sel.Where(x => !x.IsDir).Select(x => x.FullPath).ToList()); return; }   // picker mode: the files are the answer
        foreach (var f in sel.Where(x => !x.IsDir)) OpenFile(f.FullPath);
    }

    /// The folder a shortcut (.lnk) points to, or null. Handed to Windows, a folder shortcut opened in File Explorer.
    internal static string? FolderBehind(string path)
    {
        if (Mtp.Is(path)) return null;
        if (Reach.Dir(path)) return path;
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        try { dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!; string t = sh.CreateShortcut(path).TargetPath; return !string.IsNullOrEmpty(t) && Reach.Dir(t) ? t : null; }
        catch { return null; }
    }

    /// A file on the phone opens from a copy: it is copied into a temporary folder first, then started.
    private void OpenFromPhone(string path)
    {
        string dir = Path.Combine(PhoneEdit.Root, Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(dir);
        Flash("Copying “" + Mtp.Leaf(path) + "” from the phone…"); var h = Hwnd; Task.Run(() => PhoneEdit.CleanOld());
        Task.Run(() => ShellOps.Copy(new[] { path }, dir, h)).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            string file = Path.Combine(dir, Mtp.Leaf(path));
            if (t.Status == TaskStatus.RanToCompletion && t.Result && File.Exists(file)) { try { WatchPhoneCopy(path, file, h); Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = dir }); } catch (Exception ex) { Flash(ex.Message); } }
            else Flash(ShellOps.LastError ?? "Couldn't copy it from the phone");
        }));
    }

    private void OpenFile(string path)
    {
        if (FolderBehind(path) is { } dir) { Navigate(dir); return; }
        if (Mtp.Is(path)) { OpenFromPhone(path); return; }
        if (_pick != null) { PickDone(new List<string> { path }); return; }   // picker: Home's recent files and Quick Look's Enter answer the dialog, they never start the file
        if (!OpenWithApps.HasApp(path) && File.Exists(path)) { OpenWithWindow.Pick(this, path, Flash); return; }   // no app for this type: ours, not the Windows one that would come up
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" }); }   // a program or .bat looks for its files next to itself
        catch (Exception ex) { JobWindow.Warn(this, ex.Message); }
    }

    // ---------- file operations ----------

    /// What is cut on the clipboard right now (from here, another DeskDrawer window or File Explorer) is drawn dimmed, like File Explorer does.
    private HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);
    private void SyncCut()
    {
        var c = ShellOps.ReadClipboard(); _cutPaths = new(c is { Cut: true } ? c.Value.Paths : Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var t in _tabs) foreach (var en in t.Entries ?? new()) en.IsCut = _cutPaths.Contains(en.FullPath);
    }

    private void CopySelection(bool cut)
    {
        var p = Sel().Select(x => x.FullPath).ToList(); if (p.Count == 0 || Places.Is(_tab.Current)) return;   // the bin and the network list are not files to copy
        try { ShellOps.SetClipboard(p, cut); } catch (Exception) { Flash("Another program is using the clipboard. Try again"); return; }   // WPF already retried for a second
        UpdateCommands(); SyncCut(); Flash(p.Count == 1 ? (cut ? "1 item cut" : "1 item copied") : $"{p.Count} items {(cut ? "cut" : "copied")}");
    }

    /// The full path of what is selected (or of the open folder) onto the clipboard, quoted like File Explorer's "Copy as path".
    private void CopyPaths()
    {
        var p = Sel().Select(x => "\"" + (Places.IsNet(x.FullPath) ? x.FullPath[Places.NetTag.Length..] : x.FullPath) + "\"").ToList(); if (InBin) return; if (p.Count == 0 && !IsVirtual(_tab.Current)) p.Add("\"" + _tab.Current + "\""); if (p.Count == 0) return;
        try { Clipboard.SetText(string.Join("\r\n", p)); Flash(p.Count == 1 ? "Path copied" : $"{p.Count} paths copied"); } catch { }
    }

    private string PasteTarget() => Sel() is { Count: 1 } s && s[0].IsDir ? s[0].FullPath : _tab.Current!;

    private void Paste(string destDir)
    {
        if ((IsVirtual(destDir) && !Mtp.Is(destDir)) || ShellOps.ReadClipboard() is not { } clip) return;
        var (paths, cut) = clip; bool sameFolder = paths.All(p => string.Equals(Path.GetDirectoryName(p), destDir, StringComparison.OrdinalIgnoreCase));
        if (cut && sameFolder) return;
        EventWaitHandle? moving = null;
        if (cut && (moving = ClaimMove(paths)) == null) { Flash("Those files are already being moved"); return; }
        Transfer(paths, destDir, cut, sameFolder, fromClipboard: true, moving);   // a cut stays on the clipboard until the files have really moved
    }

    /// One move per cut: the clipboard keeps the files until they have moved, so a second Ctrl+V (here or in another window) would start the move again. Null = already claimed.
    internal static EventWaitHandle? ClaimMove(IEnumerable<string> paths)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", paths).ToUpperInvariant())));
        var h = new EventWaitHandle(false, EventResetMode.ManualReset, "DeskDrawer-moving-" + key, out bool mine);
        if (mine) return h;
        h.Dispose(); return null;
    }

    internal Func<string, bool>? AskStub;   // the self-test answers instead of a person

    /// The question before anything is deleted from a place with no Recycle Bin.
    private bool SureForGood(string what) => AskStub?.Invoke(what) ?? JobWindow.AskModal(this, "Delete", $"Delete {what} for good?",
        "It can't go to the Recycle Bin from here (a phone, USB drive or network folder has none), and Ctrl+Z can't bring it back.", new[] { "Cancel", "Delete" }, 0) == 1;

    private void DeleteSelection(bool permanent)
    {
        var sel = Sel(); if (sel.Count == 0 || InHome || Places.IsNet(_tab.Current)) return;
        if (InBin) permanent = true;   // the bin has nothing below it: Delete here is for good, and Windows asks first
        var p = sel.Select(x => x.FullPath).ToList(); var owner = Hwnd;
        string what = sel.Count == 1 ? "“" + sel[0].Name + "”" : $"{sel.Count:N0} items", dir = _tab.Current!;
        var next = NeighbourOf(sel);   // like File Explorer: the item after (or before) the deleted ones takes the selection, so Delete can be pressed again
        bool asked = false;
        if (!permanent && p.Any(x => !ShellOps.CanRecycle(x)))
        {   // a phone, USB stick or network folder has no Recycle Bin: say so before, instead of claiming afterwards that Ctrl+Z can bring it back
            if (!SureForGood(what)) { Flash("Nothing was deleted"); return; }
            permanent = true; asked = true;
        }
        RunOp(() => { bool ok = ShellOps.Delete(p, owner, permanent, asked); if (!ok && !_closeWhenIdle) ShellOps.LastError ??= p.All(x => Places.IsBinItem(x) ? Path.Exists(x[Places.BinTag.Length..]) : Path.Exists(x)) ? "Nothing was deleted" : "Delete cancelled"; return ok; }, next == null ? null : new[] { next }, dir, () =>
        {
            if (permanent) { Flash($"Deleted {what} for good"); return; }
            Flash($"Moved {what} to the Recycle Bin. Ctrl+Z takes it back");
            PushDelete(what, p);
        });
    }

    private string? NeighbourOf(List<FileEntry> sel)
    {
        var all = List.Items.Cast<FileEntry>().ToList(); var at = sel.Select(x => all.IndexOf(x)).Where(i => i >= 0).ToList(); if (at.Count == 0) return null;
        for (int i = at.Max() + 1; i < all.Count; i++) if (!sel.Contains(all[i])) return all[i].FullPath;
        for (int i = at.Min() - 1; i >= 0; i--) if (!sel.Contains(all[i])) return all[i].FullPath;
        return null;
    }

    /// Runs a shell operation off the UI thread (the shell shows its own progress and conflict dialogs), then refreshes and selects the results.
    /// A failure is said out loud: it used to vanish, which is how a broken Delete went unnoticed.
    private void RunOp(Func<bool> op, IEnumerable<string>? select, string? touchedDir, Action? succeeded = null, Action? ended = null)
    {
        if (ended == null) NewAction();   // anything but Undo / Redo itself (they pass `ended`)
        Status.Text = "Working…"; var tab = _tab; var job = Jobs.Start();
        Task.Run(() => { ShellOps.LastError = null; return op(); }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            using var done = job;
            ended?.Invoke();
            string? problem = null;
            if (t.Status == TaskStatus.RanToCompletion && t.Result) succeeded?.Invoke();
            else if (t.IsFaulted) problem = "That didn't work: " + t.Exception?.GetBaseException().Message;
            else if (t.Status == TaskStatus.RanToCompletion) problem = ShellOps.LastError;   // null when you cancelled it yourself
            if (select != null && touchedDir != null && string.Equals(touchedDir, tab.Current, StringComparison.OrdinalIgnoreCase)) tab.SelectAfterLoad = new HashSet<string>(select, StringComparer.OrdinalIgnoreCase);
            foreach (var x in _tabs) if (x.Current != null) { if (x != _tab && !(SplitOn && x == _partner)) { x.Stale = true; continue; } ReloadAfterOp(x); }   // tabs out of sight re-read when you switch to them, not all at once after every delete/copy
            if (problem != null) Flash(problem); else UpdateStatus();
            if (problem != null && _closeWhenIdle) JobWindow.AskModal(this, "DeskDrawer", "That didn't work", problem, new[] { "OK" }, 0);   // the window is gone: the status line would be read by nobody
        }), TaskScheduler.Default);
    }

    /// Re-reads a tab after a file operation. While a name is being typed in it that waits and is merged in afterwards: reloading threw the typed name away.
    private void ReloadAfterOp(TabState t)
    {
        if (t.Entries?.Any(x => x.IsRenaming) == true) { if (IsSearch(t.Current)) t.Stale = true; else if (t == _tab) FolderChanged(); return; }
        if (IsSearch(t.Current)) PruneSearch(t); else LoadTab(t);
    }

    /// A search tab after a delete / move: keep its results, minus the items that no longer exist.
    private void PruneSearch(TabState tab)
    {
        if (tab.Entries == null || tab.Loading) return;
        var listed = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);   // phone folders already read in this pass
        bool Gone(FileEntry x)
        {
            if (!Mtp.Is(x.FullPath)) return !Exists(x.FullPath);
            string parent = Mtp.Parent(x.FullPath)!;
            if (!listed.TryGetValue(parent, out var names)) { try { names = Mtp.Read(parent).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase); } catch { names = new(); } listed[parent] = names; }
            return !names.Contains(x.Name);
        }
        if (tab.Entries.RemoveAll(Gone) == 0) return;
        tab.View = new ListCollectionView(tab.Entries); ApplyGrouping(tab); ApplyFilter(tab);
        Shown(tab);
    }

    private void NewItem(bool folder)
    {
        if (folder && Mtp.Is(_tab.Current)) { NewFolderOnPhone(); return; }
        if (_tab.Current == null || IsVirtual(_tab.Current)) return;
        try
        {
            string p = folder ? ShellOps.NewFolder(_tab.Current) : ShellOps.NewTextFile(_tab.Current); UndoNew(p);
            _tab.SelectAfterLoad = new HashSet<string>(new[] { p }, StringComparer.OrdinalIgnoreCase); _tab.RenameAfterLoad = p; LoadTab(_tab);
        }
        catch (Exception ex) { JobWindow.Warn(this, ex.Message); }
    }

    // ---------- inline rename ----------

    /// F2 with several files selected: type one name and they all get it, numbered, each keeping its own extension (like File Explorer).
    private List<FileEntry>? _renameGroup;
    private void RenameSelection() { var s = Sel(); if (s.Count == 0) return; if (s.Count > 1 && Mtp.Is(s[0].FullPath)) { Flash("On the phone, rename one at a time"); return; } var first = List.SelectedItem as FileEntry ?? s[0]; BeginRename(first); if (s.Count > 1) _renameGroup = new[] { first }.Concat(s.Where(x => x != first)).ToList(); }

    /// The new paths for a group rename: "Trip.jpg" over three files gives Trip (1).jpg, Trip (2).png, Trip (3).jpg; a number that is taken is skipped.
    internal static List<(string From, string To)> BatchPlan(IReadOnlyList<(string Path, bool IsDir)> items, string typed, Func<string, bool> exists)
    {
        string stem = Path.GetFileNameWithoutExtension(typed); if (items.Count > 0 && items[0].IsDir) stem = typed;
        var plan = new List<(string, string)>(); var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase); int n = 1;
        foreach (var (path, isDir) in items)
        {
            string dir = Path.GetDirectoryName(path)!, ext = isDir ? "" : Path.GetExtension(path), to;
            do to = Path.Combine(dir, $"{stem} ({n++}){ext}"); while (taken.Contains(to) || (exists(to) && !items.Any(i => string.Equals(i.Path, to, StringComparison.OrdinalIgnoreCase))));
            taken.Add(to); plan.Add((path, to));
        }
        return plan;
    }

    private void BeginRename(FileEntry e)
    {
        if (Places.Is(_tab.Current)) return;
        if (Mtp.Is(e.FullPath) && PhoneStorage(e.FullPath)) { Flash("The phone's storage can't be renamed"); return; }
        if (Mtp.Is(e.FullPath) && e.Name != Mtp.Leaf(e.FullPath)) { Flash("The phone is still renaming it"); return; }   // the new name shows before the path follows
        foreach (var x in _tab.Entries ?? new()) x.IsRenaming = false;
        _renameGroup = null;
        // a row scrolled out of view has no name box: F2 then showed nothing, and the folder stopped updating while it "was being renamed"
        if (!List.Items.Contains(e)) return;
        List.ScrollIntoView(e); List.UpdateLayout();
        e.EditName = e.Name; e.IsRenaming = true;
    }

    private void RenameBox_Visible(object s, DependencyPropertyChangedEventArgs e)
    {
        if (s is not TextBox tb || e.NewValue is not true || tb.DataContext is not FileEntry en) return;
        Dispatcher.BeginInvoke(() =>
        {
            tb.Focus(); int dot = en.IsDir ? -1 : en.Name.LastIndexOf('.');
            tb.Select(0, dot > 0 ? dot : tb.Text.Length);   // the name without its extension, like File Explorer
        }, DispatcherPriority.Input);
    }

    private void RenameBox_KeyDown(object s, KeyEventArgs e)
    {
        if (s is not TextBox { DataContext: FileEntry en }) return;
        if (e.Key == Key.Enter) { CommitRename(en); List.Focus(); e.Handled = true; }
        else if (e.Key == Key.Escape) { en.IsRenaming = false; _renameGroup = null; List.Focus(); e.Handled = true; }
    }

    private void RenameBox_Lost(object s, KeyboardFocusChangedEventArgs e) { if (s is TextBox { DataContext: FileEntry { IsRenaming: true } en }) CommitRename(en); }

    /// The list is about to change (another tab, another folder, closing): the typed name is applied first, as when clicking elsewhere. Once the box has been
    /// removed it no longer knows which file it was for, so RenameBox_Lost comes too late.
    private void KeepTypedName()
    {
        if (_tab?.Entries?.FirstOrDefault(x => x.IsRenaming) is not { } en) return;
        bool inBox = Keyboard.FocusedElement is TextBox { DataContext: FileEntry f } && f == en;
        CommitRename(en);
        if (inBox) List.Focus();
    }

    private void CommitRename(FileEntry en)
    {
        string name = en.EditName.Trim(); en.IsRenaming = false; var group = _renameGroup; _renameGroup = null;
        if (name.Length == 0 || name == en.Name) return;   // left as it was: nothing is renamed, one file or many
        if (group != null && group.Count > 1 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
        {
            var plan = BatchPlan(group.Select(g => (g.FullPath, g.IsDir)).ToList(), name, p => File.Exists(p) || Directory.Exists(p)); var done = new List<string>();
            // two steps, through temporary names: a file may be given a name that another file of the group still has
            var mid = plan.Select((p, i) => (p.From, Tmp: Path.Combine(Path.GetDirectoryName(p.From)!, $".deskdrawer-rename-{i}-{Guid.NewGuid():N}"), p.To)).ToList();
            try
            {
                foreach (var m in mid) { if (Directory.Exists(m.From)) Directory.Move(m.From, m.Tmp); else File.Move(m.From, m.Tmp); }
                foreach (var m in mid) { if (Directory.Exists(m.Tmp)) Directory.Move(m.Tmp, m.To); else File.Move(m.Tmp, m.To); done.Add(m.To); UndoRename(m.From, m.To); }
            }
            catch (Exception ex)
            {
                foreach (var m in mid) try { if (Directory.Exists(m.Tmp)) Directory.Move(m.Tmp, m.From); else if (File.Exists(m.Tmp)) File.Move(m.Tmp, m.From); } catch { }   // whatever is still on its temporary name goes back
                JobWindow.Warn(this, ex.Message);
            }
            _tab.SelectAfterLoad = new HashSet<string>(done, StringComparer.OrdinalIgnoreCase); LoadTab(_tab); return;
        }
        if (Mtp.Is(en.FullPath)) { CommitPhoneRename(en, name); return; }
        if (RenameOne(en.FullPath, en.IsDir, name, this) is not { } target) return;
        _tab.SelectAfterLoad = new HashSet<string>(new[] { target }, StringComparer.OrdinalIgnoreCase); LoadTab(_tab);
    }

    /// The one safe rename (inline and Properties): never over something else, undoable. Null when it wasn't done (and said why).
    internal string? RenameOne(string from, bool isDir, string name, Window owner)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { JobWindow.Warn(owner, "A name can't contain any of these characters:\n\\ / : * ? \" < > |"); return null; }
        string dir = Path.GetDirectoryName(from)!, target = Path.Combine(dir, name);
        if (!string.Equals(target, from, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
        { JobWindow.Warn(owner, $"\"{name}\" already exists here."); return null; }
        try { if (isDir) Directory.Move(from, target); else File.Move(from, target); }
        catch (Exception ex) { JobWindow.Warn(owner, ex.Message); return null; }
        UndoRename(from, target);
        return target;
    }

    // ---------- right-click menu ----------

    private MenuItem MI(string header, string glyph, Action act, string gesture = "", bool enabled = true, bool bold = false)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 }; icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var mi = new MenuItem { Header = header, Icon = icon, InputGestureText = gesture, IsEnabled = enabled, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        mi.Click += (_, _) => act(); return mi;
    }

    private void ShowMenu()
    {
        if (List.SelectedItems.Count == 0) { ShowBackgroundMenu(); return; }
        var sel = Sel(); if (Mtp.Is(_tab.Current)) { PhoneMenu(sel); return; }
        if (Places.Is(_tab.Current)) { PlacesMenu(sel); return; }
        var m = new ContextMenu(); _lastMenu = m;
        var items = m.Items;
        if (sel.Count > 0)
        {
            items.Add(MI("Open", "", OpenSelected, "Enter", bold: true));
            if (sel.All(x => x.IsDir)) items.Add(MI(sel.Count == 1 ? "Open in new tab" : "Open each in a new tab", "", () => { foreach (var d in sel) { AddTab(d.FullPath); } }));
            if (sel.Count == 1 && sel[0].IsDir && _pick == null) items.Add(MI("Open on the other side", "", () => OpenOnOtherSide(sel[0].FullPath)));   // split view
            if (sel.Count == 1 && !sel[0].IsDir) OpenWithApps.Warm(sel[0].FullPath);   // the app list is ready by the time "Open with" is clicked
            if (sel.Count == 1 && !sel[0].IsDir) items.Add(MI("Open with…", "", () => OpenWithWindow.Pick(this, sel[0].FullPath, Flash)));
            items.Add(new Separator());
            items.Add(MI("Cut", "", () => CopySelection(true), "Ctrl+X"));
            items.Add(MI("Copy", "", () => CopySelection(false), "Ctrl+C"));
            if (SplitOn && _partner!.Current is { } other && (!IsVirtual(other) || Mtp.Is(other)) && _pick == null)   // split view: the touch- and keyboard-friendly way across, no dragging needed
            {
                var srcs = sel.Select(x => x.FullPath).ToList(); bool same = srcs.All(x => string.Equals(Path.GetDirectoryName(x), other, StringComparison.OrdinalIgnoreCase));
                items.Add(MI("Copy to the other side", "", () => Transfer(srcs, other, move: false, sameFolder: same)));
                items.Add(MI("Move to the other side", "", () => Transfer(srcs, other, move: true, sameFolder: same), enabled: !same));
            }
            if (sel.Count == 1 && sel[0].IsDir) items.Add(MI("Paste into folder", "", () => Paste(sel[0].FullPath), "Ctrl+V", enabled: ShellOps.ReadClipboard() != null));
            items.Add(new Separator());
            items.Add(MI(sel.Count > 1 ? $"Rename all {sel.Count}" : "Rename", "", RenameSelection, "F2", enabled: sel.Count >= 1));
            items.Add(MI("Delete", "", () => DeleteSelection(false), "Del"));
            items.Add(new Separator());
            items.Add(MI("Copy as path", "", () => { try { Clipboard.SetText(string.Join("\r\n", sel.Select(x => "\"" + x.FullPath + "\""))); } catch { } }));
            items.Add(MI("Properties", "", ShowProperties, "Alt+Enter"));
            if (IsVirtual(_tab.Current) && sel.Count == 1) items.Add(MI("Open file location", "", () => ShowInFolder(sel[0].FullPath)));   // from search results
            AddItemExtras(items, sel);
            items.Add(new Separator());
            var paths = sel.Select(x => x.FullPath).ToList();
            items.Add(MoreMenu(paths, sel.All(x => x.IsDir)));
        }
        m.PlacementTarget = List; m.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint; m.IsOpen = true;
    }

    /// Entries DeskDrawer's own menu already has.
    private static readonly HashSet<string> OwnEntries = new(StringComparer.OrdinalIgnoreCase)
    { "Open", "Open in new tab", "Open in new window", "Open in DeskDrawer", "Open with...", "Open with…", "Open in Terminal", "Cut", "Copy", "Paste", "Delete", "Rename", "Copy as path", "Properties" };

    /// "More options": the Windows and other apps' entries (Send to, Share, OneDrive, antivirus...) as a submenu that is there at once.
    private MenuItem MoreMenu(List<string> paths, bool allDirs)
    {
        var more = MI("More options", "\uE712", () => { });
        void Fill(ItemCollection into, List<ShellMenu.ShellEntry> entries, string[] trail)
        {
            foreach (var e in entries)
            {
                if (e.Separator) { if (into.Count > 0 && into[^1] is not Separator) into.Add(new Separator()); continue; }
                if (e.Disabled || (trail.Length == 0 && OwnEntries.Contains(e.Text)) || into.OfType<MenuItem>().Any(x => Equals(x.Header, e.Text))) continue;
                var names = trail.Append(e.Text).ToArray(); var mi = new MenuItem { Header = e.Text };
                if (e.Icon != null) mi.Icon = new Image { Source = e.Icon, Width = 16, Height = 16, Stretch = Stretch.Uniform };
                if (e.Children != null) { Fill(mi.Items, e.Children, names); KeepSide(mi); }
                else if (names.Length == 2 && names[0] == "Open with" && paths.Count == 1 && !allDirs && e.Text.StartsWith("Choose", StringComparison.OrdinalIgnoreCase)) mi.Click += (_, _) => OpenWithWindow.Pick(this, paths[0], Flash);   // Windows' own "Choose another app" dialog is replaced by ours
                else mi.Click += (_, _) => RunWindowsEntry(paths, names);
                into.Add(mi);
            }
        }
        if ((allDirs ? ShellMenu.FolderSample : KindSample(paths) ?? ShellMenu.FileSample) is { } sample) Fill(more.Items, sample, Array.Empty<string>());
        if (paths.All(InOneDrive))   // OneDrive's own two: the sample file isn't in OneDrive, so they are not among the entries read ahead
        {
            if (more.Items.Count > 0 && more.Items[^1] is not Separator) more.Items.Add(new Separator());
            bool kept = paths.All(p => (File.Exists(p) || Directory.Exists(p)) && ((int)File.GetAttributes(p) & 0x80000) != 0);   // FILE_ATTRIBUTE_PINNED
            more.Items.Add(MI("Always keep on this device", kept ? Check : "", () => RunWindowsEntry(paths, new[] { "Always keep on this device" })));
            more.Items.Add(MI("Free up space", "", () => RunWindowsEntry(paths, new[] { "Free up space" })));
        }
        KeepSide(more);
        return more;
    }

    /// The entries for the kind of file selected ("Run as administrator", "Mount", "Set as desktop background"), when they are all one kind and it has been read.
    private static List<ShellMenu.ShellEntry>? KindSample(List<string> paths)
    {
        var kinds = paths.Select(p => Path.GetExtension(p).ToLowerInvariant()).Distinct().ToList();
        if (kinds.Count != 1 || (kinds[0] == ".lnk" && FolderBehind(paths[0]) != null)) return null;
        return ShellMenu.KindSample(kinds[0]);
    }

    /// Which side a submenu opens on. WPF sends every level to the side Windows prefers (left, with the right-handed setting), so when "More options" only
    /// fitted on the right, "Open with" went left again, on top of the first menu. Now a third menu carries on the way the second one went, and the
    /// second one only takes a side that has room for both.
    private void KeepSide(MenuItem mi) => mi.Loaded += (_, _) =>
    {
        var parent = ItemsControl.ItemsControlFromItemContainer(mi) as MenuItem;
        if (parent == null && !mi.Items.OfType<MenuItem>().Any(x => x.HasItems)) return;   // nothing opens beyond it: WPF's own choice is fine
        if (mi.Template.FindName("PART_Popup", mi) is not System.Windows.Controls.Primitives.Popup popup) return;
        popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom; popup.HorizontalOffset = popup.VerticalOffset = 0;
        popup.CustomPopupPlacementCallback = (size, target, _) =>
        {
            double x = mi.PointToScreen(new Point()).X; bool right;
            if (parent != null) right = x > parent.PointToScreen(new Point()).X;
            else
            {
                var mon = new SMon { Size = System.Runtime.InteropServices.Marshal.SizeOf<SMon>() }; SideMonitorInfo(SideMonitor(Hwnd, 2), ref mon);
                right = SubmenuGoesRight(x - mon.Work.L, mon.Work.R - (x + target.Width), size.Width * 1.9, !SystemParameters.MenuDropAlignment);   // 1.9: this menu and a narrower one after it
            }
            var r = new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(target.Width - 6, -8), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal);
            var l = new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(6 - size.Width - 16 * System.Windows.Media.VisualTreeHelper.GetDpi(mi).DpiScaleX, -8), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal);   // 16: the shadow margins, which size leaves out
            return right ? new[] { r, l } : new[] { l, r };
        };
    };

    /// The preferred side if both menus fit there, else the other if they fit there, else whichever has more room.
    internal static bool SubmenuGoesRight(double roomLeft, double roomRight, double need, bool preferRight)
    {
        if ((preferRight ? roomRight : roomLeft) >= need) return preferRight;
        if ((preferRight ? roomLeft : roomRight) >= need) return !preferRight;
        return roomRight > roomLeft;
    }

    internal static bool InOneDrive(string path) => new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
        .Any(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 } root && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    /// Runs one of those entries: now the real Windows menu for these files is built (in the background) and the entry of that name is picked in it.
    private async void RunWindowsEntry(List<string> paths, string[] names)
    {
        int x = (int)_menuScreen.X, y = (int)_menuScreen.Y;
        void Failed(Exception ex) => Dispatcher.BeginInvoke(() => JobWindow.Warn(this, ex.Message));
        try
        {
            var building = ShellMenu.OpenAsync(Hwnd, paths, false);
            if (await Task.WhenAny(building, Task.Delay(300)) != building) Flash(names[^1] + "…");
            var session = await building;
            if (session != null && ShellMenu.Find(session.Items, names) is { } e) session.Invoke(e.Id, x, y, Failed);
            else Flash("\"" + names[^1] + "\" isn't available for this");
            session?.Dispose();   // queued behind the command on the same thread
        }
        catch (Exception ex) { Failed(ex); }
    }

    private void List_RightDown(object s, MouseButtonEventArgs e)
    {
        _menuScreen = PointToScreen(e.GetPosition(this));
        var en = EntryUnder(e.OriginalSource);
        if (en == null) List.UnselectAll();
        else if (!List.SelectedItems.Contains(en)) { List.SelectedItems.Clear(); List.SelectedItems.Add(en); }
        List.Focus();
    }

    private void List_RightUp(object s, MouseButtonEventArgs e) { ShowMenu(); e.Handled = true; }
    private void Background_RightClick(object s, MouseButtonEventArgs e) { if (!e.Handled) { _menuScreen = PointToScreen(e.GetPosition(this)); List.UnselectAll(); ShowMenu(); } }

    private void List_MiddleDown(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && EntryUnder(e.OriginalSource) is { IsDir: true } d) { AddTab(d.FullPath); e.Handled = true; }
    }

    // ---------- drag and drop (to Explorer, from Explorer, between folders) ----------

    /// The cards open on a single click, but people double-click a drive the way File Explorer taught them: the first click swapped the page for the folder's list, and the second
    /// landed on whatever now sits under the pointer (and, as the second click of a double-click, opened it: a file there started its program, which looked like a new window).
    /// So the second click of a double-click that began on a card is swallowed.
    private long _cardClickAt = -10_000_000;   // "long ago" (long.MinValue overflowed in the subtraction below and swallowed EVERY double-click)
    internal bool SwallowCardContinuation(int clickCount) => clickCount >= 2 && Environment.TickCount64 - _cardClickAt <= Native.GetDoubleClickTime();

    private void List_PreviewDown(object s, MouseButtonEventArgs e)
    {
        if (SwallowCardContinuation(e.ClickCount)) { e.Handled = true; return; } TestTrace = "press, lazy=" + _lazyPress;
        var under = EntryUnder(e.OriginalSource); _dragStart = e.GetPosition(null); _pendingSingle = null;
        if (OnTick(e.OriginalSource)) { DisarmRename(); _mqArmed = false; _dragItem = null; return; }   // the box toggles itself: no drag, no selection box, no rename
        if (_lazyPress)   // the window is behind another app and stays there for this press (MainWindow.DragBehind.cs): grab the selection and touch NOTHING else. No Focus() (it would activate
        {                 // the window), no rename timer, no selection box; the row itself never sees the press, so it cannot focus or reselect either.
            e.Handled = true; _mqArmed = false; DisarmRename(); TestTrace = "lazy press on " + (under?.Name ?? "nothing") + " from " + e.OriginalSource?.GetType().Name;
            if (under != null && List.SelectedItems.Contains(under)) { _dragItem = under; if (List.SelectedItems.Count > 1) _pendingSingle = under; List.CaptureMouse(); }   // capture (it does not activate): the pointer may leave the list before it has moved far enough to count as a drag
            else { _dragItem = null; EndLazyPress(true); }
            return;
        }
        bool grab = OnContent(e.OriginalSource as DependencyObject) || (under != null && List.SelectedItems.Contains(under) && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0);
        _dragItem = grab ? under : null;   // a name or icon is grabbed to drag a file, and so is ANY part of a row that is already selected (you are dragging the selection out); the blank part of an unselected row starts the selection box
        ArmRename(e, OnContent(e.OriginalSource as DependencyObject) ? _dragItem : null); if (grab) _mqArmed = false; else MarqueeArm(e, under);
        // pressing on one of several selected rows must not collapse the selection: that is how you drag them all
        if (_dragItem != null && List.SelectedItems.Count > 1 && List.SelectedItems.Contains(_dragItem) && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
        { _pendingSingle = _dragItem; e.Handled = true; List.Focus(); }
    }

    private void List_PreviewMove(object s, MouseEventArgs e)
    {
        if (_mqActive) { e.Handled = true; if (Frame() is { } f0) MarqueeMoveTo(e.GetPosition(f0)); return; }   // the selection box follows the pointer
        if (_mqArmed && e.LeftButton == MouseButtonState.Pressed && Frame() is { } f1)
        {
            var q = e.GetPosition(f1);
            if (Math.Abs(q.X - _mqPress.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(q.Y - _mqPress.Y) >= SystemParameters.MinimumVerticalDragDistance) { MarqueeBegin(); e.Handled = true; }
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null || Places.Is(_tab.Current)) { return; }
        var p = e.GetPosition(null);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (!List.SelectedItems.Contains(_dragItem)) { List.SelectedItems.Clear(); List.SelectedItems.Add(_dragItem); }
        var paths = Sel().Select(x => x.FullPath).ToArray(); _dragItem = null; _pendingSingle = null;
        _lazyPress = false;   // a drag from behind another app: it started, so the window stays where it is (the release happens inside the drag loop, often over that other app)
        List.ReleaseMouseCapture(); Mouse.Capture(null);   // the list held the mouse for its own selection: hand it to the drag, or it keeps "pressing" after the drop
        const uint okEffects = 1 | 2 | 4;   // copy, move, link
        if (paths.Any(Mtp.Is)) DragDrop.DoDragDrop(List, PhoneData(paths), DragDropEffects.Copy | DragDropEffects.Move);   // only within DeskDrawer: a phone's items are not files File Explorer could take
        else if (!ShellMenu.Drag(paths, Hwnd, okEffects, out _))
            DragDrop.DoDragDrop(List, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        _mqArmed = false; e.Handled = true;   // the button was let go inside the drag loop (often over another app): nothing here is still being pressed
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_pendingSingle != null) { var one = _pendingSingle; _pendingSingle = null; List.SelectedItems.Clear(); List.SelectedItems.Add(one); }   // it was a click, not a drag
        MarqueeEnd();
        if (_lazyPress) { _dragItem = null; EndLazyPress(true); List.ReleaseMouseCapture(); return; }   // a click on a window that was behind brings it forward and does nothing else (it must not start a rename)
        StartRenameTimer(_dragItem);   // _dragItem is cleared the moment a drag starts, so a drag never renames
        _dragItem = null;
    }

    internal static DataObject PhoneData(string[] paths) { var d = new DataObject(); d.SetData(Mtp.Format, string.Join("\n", paths)); return d; }

    private static DragDropEffects EffectFor(string[] src, string dest, DragDropKeyStates keys)
    {
        if (IsVirtual(dest) && !Mtp.Is(dest)) return DragDropEffects.None;
        if (src.Any(p => string.Equals(p, dest, StringComparison.OrdinalIgnoreCase) || dest.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;   // into itself
        if ((keys & DragDropKeyStates.ControlKey) != 0) return DragDropEffects.Copy;
        if ((keys & DragDropKeyStates.ShiftKey) != 0) return DragDropEffects.Move;
        if (Mtp.Is(dest) || Mtp.Is(src[0])) return DragDropEffects.Copy;   // between the PC and a phone: a copy unless Shift says move
        return string.Equals(Path.GetPathRoot(src[0]), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase) ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    /// What a drag carries: files from the PC (a file-drop list), or items that include a phone's (our own text format).
    internal static string[]? Dropped(IDataObject d) => d.GetDataPresent(Mtp.Format) ? (d.GetData(Mtp.Format) as string)?.Split('\n') : d.GetDataPresent(DataFormats.FileDrop) ? d.GetData(DataFormats.FileDrop) as string[] : null;

    private string ListDropTarget(DragEventArgs e) => EntryUnder(e.OriginalSource) is { IsDir: true } d ? d.FullPath : _tab.Current!;

    private void List_DragOver(object s, DragEventArgs e)
    {
        e.Effects = Dropped(e.Data) is { Length: > 0 } src ? EffectFor(src, ListDropTarget(e), e.KeyStates) : DragDropEffects.None;
        e.Handled = true;
    }

    private void List_Drop(object s, DragEventArgs e) { DoDrop(e, ListDropTarget(e)); e.Handled = true; }

    private void DoDrop(DragEventArgs e, string dest)
    {
        if (Dropped(e.Data) is not { Length: > 0 } src) return;
        var fx = EffectFor(src, dest, e.KeyStates); if (fx == DragDropEffects.None) return;
        bool sameFolder = src.All(p => string.Equals(Path.GetDirectoryName(p), dest, StringComparison.OrdinalIgnoreCase));
        if (fx == DragDropEffects.Move && sameFolder) return;
        Transfer(src, dest, fx == DragDropEffects.Move, sameFolder);
    }

    private static TreeViewItem? TreeItemOf(object? src) { var d = AsVisual(src as DependencyObject); while (d != null && d is not TreeViewItem) d = VisualTreeHelper.GetParent(d); return d as TreeViewItem; }

    private void Tree_DragOver(object s, DragEventArgs e)
    {
        if (QuickDrag(e, false)) return;
        e.Effects = TreeItemOf(e.OriginalSource) is { Tag: string path } && path != Placeholder && Dropped(e.Data) is { Length: > 0 } src ? EffectFor(src, path, e.KeyStates) : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tree_Drop(object s, DragEventArgs e) { if (QuickDrag(e, true)) return; if (TreeItemOf(e.OriginalSource) is { Tag: string path } && path != Placeholder) DoDrop(e, path); e.Handled = true; }

    private void Tree_MouseDown(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && TreeItemOf(e.OriginalSource) is { Tag: string path } && path != Placeholder) { AddTab(path); e.Handled = true; }
    }

    // ---------- folder tree ----------

    private TreeViewItem Node(string text, string? path, string glyph, bool lazy)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var g = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        g.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        sp.Children.Add(g); sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new TreeViewItem { Header = sp, Tag = path };
        if (lazy && path != null) IconCache.PathIcon(path, false, src => { if (sp.Children[0] is TextBlock) SwapIcon(sp, src); });   // the ordinary folder picture
        if (lazy && path != null)
        {
            item.Items.Add(new TreeViewItem { Tag = Placeholder });
            item.Expanded += (_, e) => { if (e.OriginalSource == item) FillChildren(item); };
        }
        return item;
    }

    private void FillChildren(TreeViewItem item)
    {
        if (item.Items.Count != 1 || (item.Items[0] as TreeViewItem)?.Tag as string != Placeholder) return;
        string path = (string)item.Tag;
        Task.Run(() =>
        {
            var dirs = new List<string>();
            try
            {
                foreach (var d in new DirectoryInfo(path).EnumerateDirectories())
                    if ((d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0) dirs.Add(d.FullName);
                dirs.Sort((a, b) => StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b)));
            }
            catch { }
            Dispatcher.BeginInvoke(() =>
            {
                item.Items.Clear();
                foreach (var d in dirs) item.Items.Add(Node(Path.GetFileName(d), d, "", lazy: true));
            });
        });
    }

    /// The OneDrive folders signed in on this PC. OneDrive's own registry entries first: the OneDriveConsumer / OneDriveCommercial variables are missing on some PCs,
    /// and a DeskDrawer that was already running in the background when OneDrive was set up never sees them.
    internal static List<(string Path, string Name)> CloudRoots(bool envToo = true)
    {
        var found = new List<(string Path, string Name)>();
        void Add(string? p, string name) { p = p?.TrimEnd('\\'); if (!string.IsNullOrEmpty(p) && Reach.Dir(p) && !found.Any(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase))) found.Add((p, name)); }
        try
        {
            using var acc = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (var n in acc?.GetSubKeyNames().OrderBy(n => n == "Personal" ? 0 : 1) ?? Enumerable.Empty<string>())
            { using var k = acc!.OpenSubKey(n); Add(k?.GetValue("UserFolder") as string, n == "Personal" ? "OneDrive - Personal" : "OneDrive - Work"); }
        }
        catch { }
        if (envToo)
            foreach (var (v, name) in new[] { ("OneDriveConsumer", "OneDrive - Personal"), ("OneDriveCommercial", "OneDrive - Work"), ("OneDrive", "OneDrive") })
            {
                Add(Environment.GetEnvironmentVariable(v), name);
                try { using var env = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment"); Add(env?.GetValue(v) as string, name); } catch { }
            }
        return found;
    }

    private void BuildTree()
    {
        var home = Node("Home", HomeTag, "", false); Tree.Items.Add(home);
        Tree.Items.Add(Node("Recent", RecentTag, "\uE81C", false));
        var clouds = CloudRoots();
        var cloudNodes = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, name) in clouds) { var n = Node(Path.GetFileName(path) is { Length: > 0 } f && f != "OneDrive" ? f : name, path, "", lazy: true); Tree.Items.Add(n); cloudNodes[path] = n;
            var cloud = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15, Foreground = new SolidColorBrush(Color.FromRgb(0x4C, 0xB0, 0xF5)), VerticalAlignment = VerticalAlignment.Center };
            var sp = (StackPanel)n.Header; sp.Children.RemoveAt(0); sp.Children.Insert(0, new Border { Child = cloud, Margin = new Thickness(0, 0, 9, 0) }); }   // OneDrive's blue cloud; a Border, so the plain-folder icon never replaces it
        if (cloudNodes.Count > 0) Pinned.DisplayNames(cloudNodes.Keys.ToList(), names =>   // "Your Name - Personal", as File Explorer labels them
        {
            foreach (var (p, label) in names) if (cloudNodes.TryGetValue(p, out var n) && n.Header is StackPanel { Children.Count: > 1 } sp && sp.Children[1] is TextBlock tb) tb.Text = label;
        });

        var quick = Node("Quick access", QuickTag, "", false);
        string downloads = KnownDownloads();
        foreach (var (name, path) in new[]
        {
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)), ("Downloads", downloads),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)), ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)), ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
        })
            if (path.Length > 0 && Reach.Dir(path)) quick.Items.Add(Node(name, path, "", lazy: true));
        quick.IsExpanded = true; Tree.Items.Add(quick);
        foreach (TreeViewItem q in quick.Items) ExactIcon(q);
        _quick = quick; RefreshPins();   // swap the standard six for what is pinned in File Explorer's Quick access

        var pc = Node("This PC", ThisPcTag, "", false);
        _pc = pc; SyncTreeDrives();
        pc.IsExpanded = true; Tree.Items.Add(pc); BuildPlacesTree();
        SyncTreePhones(noticed: false);   // phones: no drive letter; found in the background, their folders open in the main view (MainWindow.Phone.cs)
    }

    private TreeViewItem? _pc;

    /// The drive letters under This PC, in step with what is plugged in now (the tree used to be filled once, at start, so a disk plugged in later never showed).
    /// Nodes already there are kept, so open ones stay open; phones stay below the drives.
    private void SyncTreeDrives()
    {
        if (_pc == null) return;
        var now = DriveInfo.GetDrives().Where(d => CardSlots.Listed(d.Name)).ToArray();   // an empty card slot is not a drive to show
        foreach (var gone in _pc.Items.OfType<TreeViewItem>().Where(n => n.Tag is string t && !Mtp.Is(t) && !now.Any(d => d.Name == t)).ToList()) _pc.Items.Remove(gone);
        for (int i = 0; i < now.Length; i++)   // both lists are in letter order
        {
            var d = now[i];
            if (i < _pc.Items.Count && _pc.Items[i] is TreeViewItem { Tag: string t } && t == d.Name) continue;
            string label = "";
            if (!Labels.TryGetValue(d.Name, out label!)) { label = ""; try { label = Reach.Dir(d.Name) && d.IsReady ? d.VolumeLabel : ""; } catch { } }   // the label read in the background first: a sleeping disk must not hold the window   // Reach first: IsReady on a network drive that is gone blocks the window
            string text = (label.Length > 0 ? label : d.DriveType == DriveType.Removable ? "Removable disk" : d.DriveType == DriveType.Network ? "Network drive" : "Local disk") + " (" + d.Name.TrimEnd('\\') + ")";
            var node = Node(text, d.Name, "", lazy: true);
            _pc.Items.Insert(i, node); ExactIcon(node);
        }
    }

    private static Image TreeIcon(ImageSource src) => new() { Source = src, Width = 16, Height = 16, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };

    /// This folder's own shell picture (Downloads' arrow, Desktop's, a drive...), instead of the yellow folder.
    private static void ExactIcon(TreeViewItem item)
    {
        if (item.Tag is not string path || item.Header is not StackPanel sp) return;
        IconCache.PathIcon(path, true, src => SwapIcon(sp, src));
    }

    private static void SwapIcon(StackPanel sp, ImageSource src) { sp.Children.RemoveAt(0); sp.Children.Insert(0, TreeIcon(src)); }

    internal static string KnownDownloads()
    {
        try { if (SHGetKnownFolderPath(FolderDownloads, 0, IntPtr.Zero, out var p) == 0) { var s = Marshal.PtrToStringUni(p) ?? ""; Marshal.FreeCoTaskMem(p); return s; } } catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private void Tree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!_qMoving && e.NewValue is TreeViewItem { Tag: string path } && path != Placeholder) Navigate(path);
    }

    /// Clicking the item that is already selected goes back to it (Local Disk (C:), then into PerfLogs, then Local Disk (C:) again). The tree only reports a change of
    /// selection, so that click used to do nothing. Only a press that started on an item already selected counts: a new selection has already navigated on the press,
    /// and the expand arrow only expands.
    private TreeViewItem? _treeReclick;
    private void Tree_LeftDown(object s, MouseButtonEventArgs e) { if (!QuickDown(e)) _treeReclick = TreeReclickOf(e); }
    private TreeViewItem? TreeReclickOf(MouseButtonEventArgs e) => OnTreeArrow(e.OriginalSource) ? null : TreeItemOf(e.OriginalSource) is { IsSelected: true } item ? item : null;
    private void Tree_LeftUp(object s, MouseButtonEventArgs e)
    {
        if (QuickUp(e)) return;
        var item = _treeReclick; _treeReclick = null;
        if (item == null || TreeItemOf(e.OriginalSource) != item || !item.IsSelected || item.Tag is not string path || path == Placeholder) return;
        if (_tab.Current != null && string.Equals(_tab.Current.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;   // already there
        Navigate(path);
    }
    private static bool OnTreeArrow(object? src)
    {
        for (var d = AsVisual(src as DependencyObject); d != null && d is not TreeViewItem; d = VisualTreeHelper.GetParent(d)) if (d is System.Windows.Controls.Primitives.ToggleButton) return true;
        return false;
    }
}
