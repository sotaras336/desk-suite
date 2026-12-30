using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskDrawer;

/// Picker mode: the real DeskDrawer window (tabs, path bar, search, folder tree, every view, preview) standing in for another app's Open / Save dialog, with one extra bar at the
/// bottom: file name, the dialog's own file types, and its Open / Save button. DialogSwitch opens it and types the answer into the hidden dialog. It never saves the session
/// (your own tabs and window size stay as they were) and never goes to the background.
public partial class MainWindow
{
    public sealed record PickRequest(string Folder, string Name, string Button, string[] Types, int TypeIndex, string Title, int L, int T, int R, int B, bool IsFolder = false, bool IsSave = false, bool Old = false);   // IsFolder: the dialog asks for a folder (read from its structure: its button can say anything, "Upload" in Chrome-based apps)

    private PickRequest? _pick;
    private string[] _pickPatterns = Array.Empty<string>(); private int _pickType; private bool _pickAll, _pickSave;
    /// The chosen full paths (null = cancelled) and which of the dialog's file types was chosen.
    public List<string>? Result { get; private set; }
    public int TypeIndex => _pickType;

    /// One picker window is built once and kept (hidden) between dialogs: building and first drawing the whole DeskDrawer window took 0.5-0.8 s every time,
    /// which is the lag you saw. Showing a window that has been drawn before takes a fraction of that.
    private static MainWindow? _spare;

    public static MainWindow ForPick(string folder, string name, string button, string[] types, int typeIndex, string title, int l, int t, int r, int b, bool isFolder = false, bool isSave = false, bool old = false)
    {
        var req = new PickRequest(folder, name, string.IsNullOrWhiteSpace(button) ? "Open" : button, types, typeIndex, title, l, t, r, b, isFolder, isSave, old);
        var w = _spare ?? new MainWindow(req); _spare = null; w.PickUse(req); return w;
    }

    /// Built and drawn once, off screen and invisible, so even the first dialog opens fast (only while the switch is on).
    public static void PrewarmPicker()
    {
        if (_spare != null) return;
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var w = new MainWindow(new PickRequest(docs, "", "Open", Array.Empty<string>(), -1, "", 0, 0, 0, 0)) { ShowActivated = false, Opacity = 0 };
        var (sw, sh) = PickSaved(); w.Width = sw > 0 ? sw : 820; w.Height = sh > 0 ? sh : 560;   // the first move to a dialog used to lay the whole window out again (0.2 s)
        w.ContentRendered += Rendered; w.Show();
        void Rendered(object? s, EventArgs e) { w.ContentRendered -= Rendered; w.Hide(); w.Opacity = 1; w.ShowActivated = true; _spare ??= w; }
    }

    /// Shows the picker for the request it was given, over the dialog, with the file-name box ready.
    public void PickShow()
    {
        var helper = new WindowInteropHelper(this);
        if (helper.Handle != IntPtr.Zero) PickCentre(); else { Left = -32000; Top = -32000; helper.EnsureHandle(); }   // drawn before: put it in place first, then show it (no step off screen)
        // Hidden until it has drawn the new folder: a window shown again shows an empty grey box (no glass, nothing in it) until WPF's first frame, 150-650 ms on the test PC's PC.
        ApplyChrome();   // the window may have been built (and kept ready) under another colour: dark/light frame, glass on or off
        Cloak(true); _pickCloaked = true;
        { var h = helper.Handle; if (h != IntPtr.Zero) PickSetWindowLong(h, -16 /*GWL_STYLE*/, PickGetWindowLong(h, -16) & ~0x20000 /*WS_MINIMIZEBOX*/); }   // Win+M and the window menu skip it too
        Show(); PickFront();
        Dispatcher.BeginInvoke(() => { PickCentre(); PickCentre(); PickName.Focus(); PickSelectStem(); PickFront(); PickUncloakAfterFrame(); }, System.Windows.Threading.DispatcherPriority.Loaded);   // twice: the first move can change the scale (another screen)
    }

    private bool _pickCloaked;

    /// Shown once WPF has really drawn it (two frames), and never later than 1 s whatever happens.
    private void PickUncloakAfterFrame()
    {
        if (!_pickCloaked) return;
        _pickFrames = 0; EventHandler? tick = null; var limit = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        void Go() { CompositionTarget.Rendering -= tick; limit.Stop(); if (!_pickCloaked) return; _pickCloaked = false; Cloak(false); PickFront(); }
        tick = (_, _) => { if (_pickHold) _pickFrames = 0; else if (++_pickFrames == 2) Dispatcher.BeginInvoke(Go, System.Windows.Threading.DispatcherPriority.Background); };
        CompositionTarget.Rendering += tick; int waits = 0; limit.Tick += (_, _) => { if (!_pickHold || ++waits == 3) Go(); }; limit.Start();   // the app's controls still being read: up to 3 s
    }

    /// Makes the picker the active window. Windows refuses that now and then to a program that isn't in front; borrowing the input of the window that is in front
    /// (the dialog it stands in for) is the usual way to be allowed.
    private void PickFront()
    {
        Activate();
        var me = new WindowInteropHelper(this).Handle; var fg = PickGetForegroundWindow();
        if (me == IntPtr.Zero || fg == me) return;
        uint mine = PickGetCurrentThreadId(), theirs = PickGetWindowThreadProcessId(fg, IntPtr.Zero);
        bool joined = theirs != 0 && theirs != mine && !PickIsHungAppWindow(fg) && PickAttachThreadInput(mine, theirs, true);   // never join the input of an app that is not answering: that would stall this window too
        try { PickSetForegroundWindow(me); Activate(); }
        finally { if (joined) PickAttachThreadInput(mine, theirs, false); }
    }
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern IntPtr PickGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")] private static extern bool PickSetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint PickGetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("user32.dll", EntryPoint = "IsHungAppWindow")] private static extern bool PickIsHungAppWindow(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "AttachThreadInput")] private static extern bool PickAttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")] private static extern uint PickGetCurrentThreadId();

    private void PickInit()
    {
        WindowState = WindowState.Normal;   // your own window size and maximised state stay yours
        Topmost = true; ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.Manual; Left = -32000; Top = -32000; PickBar.Visibility = Visibility.Visible;
        // Never minimised, like Windows' own Save As: a minimised picker (no taskbar button) became a title-bar strip in the bottom-left corner, under the bar,
        // that took no clicks, while the app that asked sat frozen behind its hidden dialog (a friend's PC, 27 Nov). No button, no minimise box, no SC_MINIMIZE.
        MinBtn.Visibility = Visibility.Collapsed;
        // A picker, not a file manager: a title instead of tabs, a short toolbar (cut/copy/delete... stay on the keys and the right-click menu), a slimmer tree,
        // and the status line folded into the bottom bar.
        TabDock.Visibility = Visibility.Collapsed; PickHead.Visibility = Visibility.Visible; StatusRow.Height = new GridLength(0); TreeCol.Width = new GridLength(200);
        var c = CmdBar.Children; c.Clear();
        c.Add(_new = Cmd("", "New folder", "New folder (Ctrl+Shift+N)", _ => NewItem(true)));
        c.Add(CmdLine());
        c.Add(Cmd("", "Sort", "Sort by", ShowSortMenu, chevron: true));
        c.Add(Cmd("", "View", "Preview pane, hidden files, colour", ShowViewMenu, chevron: true));
        c.Add(Cmd("", "Filter", "Show only some kinds of item", ShowFilterMenu, chevron: true));
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(Status, (_, _) => PickStatus());
        PreviewKeyDown += (_, e) =>
        {
            if (PickAsking) { PickAskKey(e); return; }
            if (e.Key == Key.Escape && (Keyboard.FocusedElement is not TextBox || Keyboard.FocusedElement == PickName) && !InSearch) { Close(); e.Handled = true; }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && e.OriginalSource is not (TextBox or ListViewItem or Button or ComboBox) && !(e.OriginalSource is ListView && Sel().Count > 0) && !(e.OriginalSource is DependencyObject o0 && ItemsControl.ContainerFromElement(List, o0) != null)) { PickCommit(); e.Handled = true; }   // the cursor is on the tree (after clicking Quick access) or nowhere: Enter saves in the open folder, as in the name box
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.T or Key.W) e.Handled = true;   // no tabs here: a hidden second tab would only confuse
        };
    }

    /// The asking app's name, under the title ("Save As  ·  Microsoft Word").
    internal void PickFor(string app) => PickHeadApp.Text = app.Length > 0 ? "for " + app : "";

    /// Where the answer will go and the folder's count / messages, in the bottom bar (the status bar is hidden in picker mode).
    private void PickStatus()
    {
        if (_pick == null) return;
        PickCount.Text = Status.Text;
        string? here = _tab?.Current is { } cur && !IsVirtual(cur) ? cur : null;
        PickWhere.Text = here == null ? (_pickSave ? "Open a folder to save in" : "Pick a file, or open a folder") : (_pickFolder ? "Chooses " : _pickSave ? "Saves in " : "Looking in ") + Friendly(here);
        PickWhere.ToolTip = here;
    }

    /// Takes one dialog's request: its folder, name, button, file types and title. The window may have answered another dialog before: everything of that one is reset.
    private void PickUse(PickRequest req)
    {
        // a folder that can't be reached (a network share that is off, a removed drive) would only flash an error and leave the picker in the PREVIOUS dialog's folder: a Save would go there unseen
        if (!IsVirtual(req.Folder) && !Reach.Dir(req.Folder)) req = req with { Folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        _pick = req; var p = req; Result = null; _pickAnswered = false; _pickAll = false; OnAnswer = null;
        RefreshPins();   // the picker is built ahead of time and reused: read the pins again, or folders pinned since then are missing
        if (_tabs.Count > 0) { foreach (var t in _tabs.Skip(1).ToList()) _tabs.Remove(t); Activate(_tabs[0]); Search.Text = ""; _tab.Filter = "";
            // the same folder as last time (the usual case: every Save goes to Downloads): keep the list that is already built and only bring it up to date, instead of reading and drawing it all again
            if (string.Equals(_tab.Current, p.Folder, StringComparison.OrdinalIgnoreCase) && _tab.Entries != null && !_tab.Loading) { List.SelectedItems.Clear(); RefreshActive(); }
            else NavigateTab(_tab, p.Folder, push: false); }
        _pickType = p.TypeIndex; _pickSave = p.IsSave || p.Button.Contains("Save", StringComparison.OrdinalIgnoreCase);
        _pickPatterns = _pickType >= 0 && _pickType < p.Types.Length ? DialogSwitch.PatternsOf(p.Types[_pickType]) : Array.Empty<string>();
        PickSays(p); PickHeadApp.Text = ""; _pickUnread = false; _pickQueued = null; PickTypeBox.Width = double.NaN;
        WindowState = WindowState.Normal;
        _pickOld = p.Old;
        _pickFolder = p.IsFolder || p.Button.Contains("Folder", StringComparison.OrdinalIgnoreCase);   // a folder picker (Quartus' "Select Folder"): the answer is a folder
        PickName.Text = _pickFolder ? "" : p.Name; PickLabel.Text = _pickFolder ? "Folder" : "File name";
        PickName.ToolTip = _pickFolder ? "Leave it empty to choose the folder that is open, or type a path" : null;
        PickTypeBox.Visibility = p.Types.Length == 0 ? Visibility.Collapsed : Visibility.Visible; PickShowType();
        foreach (var t in _tabs) ApplyFilter(t);
        PickExtraReset();
        PickStatus();
    }

    private void PickSays(PickRequest p)
    {
        Title = "DeskDrawer · " + (string.IsNullOrWhiteSpace(p.Title) ? p.Button : p.Title); PickHeadTitle.Text = string.IsNullOrWhiteSpace(p.Title) ? p.Button : p.Title;
        PickOk.Content = p.Button;
    }

    private bool _pickUnread;       // the picker is up before its dialog has been read: a press on Open / Save waits for PickReady
    private Action? _pickQueued;     // ...that press
    private const double TypeRoom = 190;   // for an app not seen since DeskDrawer started

    /// Shown before the dialog is read: room is kept for what is still coming, so nothing moves when it arrives.
    internal void PickExpect(bool extras)
    {
        _pickUnread = true; bool known = _pick!.Types.Length > 0;   // last time's types: the box gets the size they need, so usually it is already right
        PickTypeBox.Visibility = Visibility.Visible; PickShowType(); PickTypeBox.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        PickTypeBox.Width = known ? Math.Ceiling(PickTypeBox.DesiredSize.Width - PickTypeBox.Margin.Left) + 1 : TypeRoom;
        PickTypeBox.Visibility = known ? Visibility.Visible : Visibility.Hidden; PickShowType();
        if (extras) { PickExtra.MinHeight = 42; PickExtra.Visibility = Visibility.Visible; }
    }

    /// What the dialog says, for a picker that is already up. What you typed meanwhile stays.
    internal void PickFill(string name, string button, string title, string[] types, int typeIndex)
    {
        bool untouched = _pickQueued == null && PickName.Text == (_pickFolder ? "" : _pick!.Name);   // Save already pressed: the name you saw is the one saved
        var p = _pick = _pick! with { Name = name, Button = string.IsNullOrWhiteSpace(button) ? "Open" : button, Title = title, Types = types, TypeIndex = typeIndex };
        PickSays(p); _pickType = typeIndex; _pickSave |= p.Button.Contains("Save", StringComparison.OrdinalIgnoreCase);
        _pickPatterns = _pickType >= 0 && _pickType < types.Length ? DialogSwitch.PatternsOf(types[_pickType]) : Array.Empty<string>();
        _pickFolder |= p.Button.Contains("Folder", StringComparison.OrdinalIgnoreCase);
        if (_pickFolder) { PickLabel.Text = "Folder"; if (untouched) PickName.Text = ""; }
        else if (untouched && PickName.Text != name) { PickName.Text = name; if (PickName.IsKeyboardFocusWithin) PickSelectStem(); }
        PickTypeBox.Visibility = types.Length == 0 ? Visibility.Hidden : Visibility.Visible; PickShowType();
        foreach (var t in _tabs) ApplyFilter(t);
        if (_pickSave || _pickFolder) _pickMany = false;   // the button's word can be what says it saves (older dialogs)
        PickStatus();
    }

    /// Everything the dialog had to say is in: a press made before that goes through now.
    internal void PickReady() { _pickUnread = false; var go = _pickQueued; _pickQueued = null; go?.Invoke(); }

    /// The file-type filter of the list: the dialog's patterns for the chosen type (none = everything).
    private bool _pickFolder;
    public bool PickIsFolder => _pickFolder;
    private bool PickShows(FileEntry e) => PickMatches(e.Name, e.IsDir, _pickFolder, _pickAll, _pickPatterns);
    /// Folders always show; files when "All files" is on (not in a folder picker), or they match the chosen type.
    internal static bool PickMatches(string name, bool isDir, bool folderPicker, bool all, string[] patterns) => isDir || !folderPicker && all || patterns.Length == 0 || patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, true));

    private void PickShowType()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = _pickAll ? "All files" : _pickType >= 0 && _pickType < _pick!.Types.Length ? _pick.Types[_pickType] : "", TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = double.IsNaN(PickTypeBox.Width) ? 300 : PickTypeBox.Width - 42, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10, Margin = new Thickness(10, 1, 0, 0), Foreground = (Brush)FindResource("FgDim"), VerticalAlignment = VerticalAlignment.Center });
        PickType.Content = row;
    }

    private void PickType_Click(object s, RoutedEventArgs e)
    {
        if (_pickUnread) return;   // the types on show may be last time's: nothing to choose until the dialog's own are in
        var m = new ContextMenu { PlacementTarget = PickType, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        for (int i = 0; i < _pick!.Types.Length; i++)
        {
            int k = i; var mi = new MenuItem { Header = ((!_pickAll && k == _pickType) ? "✓  " : "     ") + _pick.Types[i].Replace("_", "__") };
            mi.Click += (_, _) => PickSetType(k); m.Items.Add(mi);
        }
        var all = new MenuItem { Header = (_pickAll ? "✓  " : "     ") + "All files" }; all.Click += (_, _) => { _pickAll = true; PickShowType(); foreach (var t in _tabs) ApplyFilter(t); };
        m.Items.Add(new Separator()); m.Items.Add(all); m.IsOpen = true;
    }

    /// When saving, the extension in the file name follows the type (report.docx -> report.pdf), like Windows' dialog does.
    private void PickSetType(int k)
    {
        if (_pickSave && SwapExt(PickName.Text.Trim(), _pickPatterns, DialogSwitch.PatternsOf(_pick!.Types[k])) is { } swapped) PickName.Text = swapped;
        PickTypeBox.Width = double.NaN; _pickType = k; _pickAll = false; _pickPatterns = DialogSwitch.PatternsOf(_pick.Types[k]); PickShowType(); foreach (var t in _tabs) ApplyFilter(t);
    }

    /// The selected files show in the name box (several = quoted), as in Windows' dialog.
    private void PickSelection()
    {
        if (!_pickMany && List.SelectedItems.Count > 1)
        {
            var keep = Keyboard.FocusedElement is ListViewItem { IsSelected: true, Content: FileEntry focused } ? focused : (FileEntry)List.SelectedItems[^1]!;
            List.SelectedItems.Clear(); List.SelectedItems.Add(keep); return;
        }
        var f = Sel().Where(x => !x.IsDir).ToList();
        if (f.Count > 0) PickName.Text = string.Join(" ", f.Select(x => f.Count > 1 ? "\"" + x.Name + "\"" : x.Name));
    }

    /// The dialog's file name arrived late (see DialogSwitch.LateName): shown only if the box still holds what it was opened with. True = taken.
    internal bool PickLateName(string openedWith, string name)
    {
        if (_pickFolder || PickName.Text != openedWith) return false;
        PickName.Text = name; if (PickName.IsKeyboardFocusWithin) PickSelectStem(); return true;
    }
    /// The dialog's folder could only be read after the picker opened (see DialogSwitch.LateFolder): gone to, if the picker is still where it opened. True = taken.
    internal bool PickLateFolder(string openedIn, string folder)
    {
        if (_pick == null || !string.Equals(_tab.Current, openedIn, StringComparison.OrdinalIgnoreCase) || string.Equals(folder, openedIn, StringComparison.OrdinalIgnoreCase)) return false;
        NavigateTab(_tab, folder, push: false); return true;
    }
    /// Like Windows' dialog: the name is selected without its extension, so typing replaces "report" and keeps ".docx".
    private void PickSelectStem() => PickName.Select(0, StemLength(PickName.Text));
    internal static int StemLength(string t) { int dot = t.LastIndexOf('.'); return dot > 0 && !t.Contains('"') ? dot : t.Length; }

    private void PickName_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { PickCommit(); e.Handled = true; } }
    private void PickOk_Click(object s, RoutedEventArgs e) => PickCommit();
    private void PickCancel_Click(object s, RoutedEventArgs e) => Close();

    /// The button / Enter in the name box: a typed folder opens, a name (or several quoted names) is the answer, placed in the folder that is open.
    private void PickCommit()
    {
        if (_pickUnread) { if (_pickFolder || PickName.Text.Trim().Length > 0 || Sel().Count > 0) _pickQueued = PickCommit; return; }   // (an empty box has nothing to save yet)
        var typed = PickName.Text.Trim(); var sel = Sel();
        if (_pickFolder && typed.Length == 0)   // the selected folder, or the one that is open
        {
            string? f = sel.Count == 1 && sel[0].IsDir ? sel[0].FullPath : _tab.Current != null && !IsVirtual(_tab.Current) ? _tab.Current : null;
            if (f != null) PickDone(new List<string> { f }); else Flash("Open a folder first");
            return;
        }
        if (_pickFolder) { var p = Path.IsPathRooted(typed) ? typed : _tab.Current != null && !IsVirtual(_tab.Current) ? Path.Combine(_tab.Current, typed) : typed; if (Directory.Exists(p)) PickDone(new List<string> { p }); else Flash("No such folder"); return; }
        if (typed.Length == 0) { if (sel.Count == 1 && sel[0].IsDir) Navigate(sel[0].FullPath); return; }
        var names = PickNames(typed);
        string? here = _tab.Current != null && !IsVirtual(_tab.Current) ? _tab.Current : null;
        if (names.Any(n => !Path.IsPathRooted(n)) && here == null)   // Home, This PC, search results: no folder to put a bare name in; selected files carry their own
        {
            var picked = sel.Where(x => !x.IsDir).Select(x => x.FullPath).ToList(); if (picked.Count > 0) PickDone(picked); else Flash("Open a folder first");
            return;
        }
        var full = names.Select(n => Path.IsPathRooted(n) ? n : Path.Combine(here!, n)).ToList();
        if (full.Count == 1 && Reach.Dir(full[0])) { Navigate(full[0]); PickName.Clear(); return; }
        // Open: a name that isn't there would make Windows' own dialog come back to say so. The picker says it and stays. A URL or a wildcard is for the dialog to deal with.
        if (!_pickSave && !_pickOld && !typed.Contains("://") && typed.IndexOfAny(new[] { '*', '?' }) < 0)
        {
            var found = full.Select(PickFind).ToList(); if (found.Contains(null)) { Flash("File not found"); return; }
            full = found.Select(x => x!).ToList();
        }
        if (!_pickMany && full.Count > 1) { Flash("This app takes one file at a time"); return; }
        PickDone(full);
    }

    /// The path as it is, or with the chosen type's extension ("report" -> report.docx, as Windows' dialog finds it); null = neither is there.
    private string? PickFind(string path)
    {
        if (Reach.File(path) || Reach.Dir(path)) return path;
        return _pickPatterns.Where(p => p.StartsWith("*.")).Select(p => path + p[1..]).FirstOrDefault(Reach.File);
    }

    private void PickDone(List<string> paths)
    {
        if (_pickUnread) { _pickQueued = () => PickDone(paths); return; }   // every answer: none before the dialog has been read
        if (!_pickMany && paths.Count > 1) { Flash("This app takes one file at a time"); return; }
        Result = paths; Close();
    }

    /// The new name when the file type changes while saving (report.docx -> report.pdf); null = the name stays.
    internal static string? SwapExt(string name, string[] fromPatterns, string[] toPatterns)
    {
        static string? Ext(string[] pats) => pats.FirstOrDefault(x => x.StartsWith("*.") && x.IndexOfAny(new[] { '*', '?' }, 1) < 0) is { } x0 ? x0[1..] : null;
        string? from = Ext(fromPatterns), to = Ext(toPatterns);
        return from != null && to != null && !name.Contains('"') && name.EndsWith(from, StringComparison.OrdinalIgnoreCase) ? name[..^from.Length] + to : null;
    }
    /// What was typed in the name box: one name, or several in quotes.
    internal static List<string> PickNames(string typed)
    {
        var names = new List<string>();
        if (typed.Contains('"')) foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(typed, "\"([^\"]+)\"")) names.Add(m.Groups[1].Value); else names.Add(typed);
        return names;
    }

    /// Every way out (the buttons, Esc, the window's X) comes here first: the picker steps off screen but keeps the foreground until the dialog it answers is gone,
    /// so DialogSwitch can hand the foreground back to the app that asked. FinishPick closes it for real.
    public Action<MainWindow>? OnAnswer;
    private bool _pickAnswered;
    /// Done with this dialog: hidden and kept for the next one.
    internal void FinishPick()
    {
        // Restored while it is still a window (cloaked, so unseen): "Normal" set on a hidden one left Windows' maximised flag on the kept picker, for every later Save as.
        if (WindowState == WindowState.Maximized) { Cloak(true); _pickCloaked = true; WindowState = WindowState.Normal; }
        Hide(); if (_pickCloaked) { _pickCloaked = false; Cloak(false); }
        foreach (var t in _tabs) t.SearchStop?.Cancel();
        if (_spare == null) _spare = this;
        else if (_spare != this) { _pickDestroy = true; Dispatcher.BeginInvoke(Close); }   // a second spare would stay hidden for good: closed for real
    }
    private bool _pickDestroy;
    internal bool PickAnswered => _pickAnswered;
    private bool PickClosing()
    {
        if (_pickDestroy) return false;
        if (_ask != null) PickChose(_askEscape, sure: true);   // the X while the app's question is up: its "no"
        else if (!_pickAnswered) { _pickAnswered = true; PickRememberSize(); if (!(PickMayAsk && Result != null)) { Left = -32000; Top = -32000; }   // a Save stays up until the app has taken it: it may ask something
            var a = OnAnswer; Dispatcher.BeginInvoke(() => { if (a != null) a(this); else FinishPick(); }); }   // after the close request has returned: closing from inside it crashed
        return true;   // never really closes: it steps off screen until FinishPick hides it
    }
    internal void TestAnswer(string path) => PickDone(new List<string> { path });   // the self-test answers the way a click on a file would
    internal void TestType(string name) { PickName.Text = name; PickCommit(); }   // ...and this the way typing a name and pressing Enter would

    /// In the top-left corner of the screen the dialog is on (device pixels, so it lands on the right screen at any scaling).
    private void PickCentre()
    {
        var h = new WindowInteropHelper(this).Handle; PickGetWindowRect(h, out var me);
        var dlg = new PRECT { L = _pick!.L, T = _pick.T, R = _pick.R, B = _pick.B }; var mi = new PMONITORINFO { cbSize = Marshal.SizeOf<PMONITORINFO>() };
        PickGetMonitorInfo(PickMonitorFromRect(ref dlg, 2), ref mi);
        // The size is worked out here, for the screen the dialog is on, in that screen's own pixels. It used to be 1040 x 680 measured on the MAIN screen: about three
        // quarters of the Surface, and wrong on a second screen with another scaling. Now: about the size of the dialog it replaces (see PickSize).
        uint dpi = 96; try { PickGetDpiForMonitor(PickMonitorFromRect(ref dlg, 2), 0, out dpi, out _); } catch { } double k = Math.Max(1, dpi) / 96.0;
        int workW = mi.rcWork.R - mi.rcWork.L, workH = mi.rcWork.B - mi.rcWork.T;
        var saved = App.SnapshotFile == null ? PickSaved() : (0, 0); var (w, hh) = PickSize(workW, workH, k, dlg.R - dlg.L, dlg.B - dlg.T, saved.W, saved.H); _pickPlacedW = w; _pickPlacedH = hh; _pickScale = k; int wl = mi.rcWork.L, wt = mi.rcWork.T;
        int gap = (int)(12 * k), x = wl + gap, y = wt + gap;   // the top-left corner of that screen's usable area (the user's choice), a small gap from the edges
        PickSetWindowPos(h, IntPtr.Zero, x, y, w, hh, 0x0004 | 0x0010);
    }

    // 820 x 560 at the screen's scaling: the names, dates and types fit (the old 640 x 420 cut them), without taking over the screen (960 x 640 was too big).
    // At least the dialog it replaces, never more than 60% of the screen's width or 70% of its height.
    // Once you resize the picker yourself, your size (in layout units, so it means the same on every screen) is used from then on, kept inside the screen.
    internal static (int W, int H) PickSize(int workW, int workH, double scale, int dlgW, int dlgH, double savedW = 0, double savedH = 0)
    {
        if (savedW > 0 && savedH > 0)
            return (Math.Min(Math.Max((int)(savedW * scale), (int)(480 * scale)), workW - (int)(24 * scale)), Math.Min(Math.Max((int)(savedH * scale), (int)(360 * scale)), workH - (int)(24 * scale)));
        int maxW = (int)(workW * 0.60), maxH = (int)(workH * 0.70);
        return (Math.Min(Math.Max(dlgW, (int)(820 * scale)), maxW), Math.Min(Math.Max(dlgH, (int)(560 * scale)), maxH));
    }

    // Your own picker size: its own little file, because every DeskDrawer window saves its whole settings.json and would write an old value over it.
    private static readonly string PickSizeFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "picker-size.txt");
    private static (double W, double H)? _pickSaved;
    private static (double W, double H) PickSaved()
    {
        if (_pickSaved is { } v) return v;
        try { var p = File.ReadAllText(PickSizeFile).Split(' '); _pickSaved = (double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)); }
        catch { _pickSaved = (0, 0); }
        return _pickSaved.Value;
    }
    private int _pickPlacedW, _pickPlacedH; private double _pickScale = 1;
    /// On the way out: if you resized it (not maximised), that size becomes the picker's size from now on.
    private void PickRememberSize()
    {
        if (WindowState != WindowState.Normal || _pickPlacedW == 0) return;   // 0: never placed for a dialog (a test showed it), so nothing there is a size you chose
        var h = new WindowInteropHelper(this).Handle; if (h == IntPtr.Zero || !PickGetWindowRect(h, out var r)) return;
        int w = r.R - r.L, hh = r.B - r.T; if (Math.Abs(w - _pickPlacedW) <= 4 && Math.Abs(hh - _pickPlacedH) <= 4) return;
        _pickSaved = (Math.Round(w / _pickScale), Math.Round(hh / _pickScale));
        try { Directory.CreateDirectory(Path.GetDirectoryName(PickSizeFile)!); File.WriteAllText(PickSizeFile, FormattableString.Invariant($"{_pickSaved.Value.W} {_pickSaved.Value.H}")); } catch { }
    }
    [DllImport("shcore.dll", EntryPoint = "GetDpiForMonitor")] private static extern int PickGetDpiForMonitor(IntPtr m, int type, out uint x, out uint y);
    [StructLayout(LayoutKind.Sequential)] private struct PRECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct PMONITORINFO { public int cbSize; public PRECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll", EntryPoint = "MonitorFromRect")] private static extern IntPtr PickMonitorFromRect(ref PRECT r, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool PickGetMonitorInfo(IntPtr m, ref PMONITORINFO mi);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")] private static extern bool PickGetWindowRect(IntPtr h, out PRECT r);
    [DllImport("user32.dll", EntryPoint = "GetWindowLong")] private static extern int PickGetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLong")] private static extern int PickSetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")] private static extern bool PickSetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
