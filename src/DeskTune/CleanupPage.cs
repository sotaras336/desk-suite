using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskTune;

/// The "Free up disk space" page. It takes the whole window until Back: scan, tick, look at the files, confirm, delete. Nothing is deleted any other way.
public sealed partial class MainWindow
{
    private Grid? _clean;
    private Grid _cleanBody = null!;
    private StackPanel _cleanList = null!;
    private TextBlock _cleanStatus = null!, _cleanDeleteText = null!;
    private TapBorder _cleanDelete = null!, _cleanRescan = null!;
    private FrameworkElement? _ask;
    private List<CleanScan> _scans = new();
    private readonly Dictionary<string, bool> _cleanTicks = new();
    private CancellationTokenSource? _cleanStop;
    private const string StopLabel = "Stop", AgainLabel = "Scan again";

    internal void OpenCleanup() => OpenCleanup(true);

    /// The administrator copy that "Include system folders" started: the boxes as you left them.
    internal void TakeTicks(string[] args) { foreach (var t in Cleanup.ReadTicks(args)) _cleanTicks[t.Key] = t.Value; }

    internal void OpenCleanup(bool scan)
    {
        if (_clean != null) return;
        var root = (Grid)Content;
        foreach (UIElement c in root.Children) c.Visibility = Visibility.Collapsed;
        _clean = new Grid(); Grid.SetRowSpan(_clean, 3); root.Children.Add(_clean);
        _cleanBody = new Grid(); _clean.Children.Add(_cleanBody);
        _cleanBody.RowDefinitions.Add(new RowDefinition()); _cleanBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var page = new StackPanel { Margin = new Thickness(0, 22, 0, 24) };
        var back = Pill("\uE72B", "Back", "Back to the switches", CloseCleanup); back.HorizontalAlignment = HorizontalAlignment.Left; page.Children.Add(back);
        var title = Text("Free up disk space", 28, "Fg", FontWeights.SemiBold); title.Margin = new Thickness(0, 8, 0, 0); page.Children.Add(title);
        page.Children.Add(Wrapped("Tick what to delete. Deleting can't be undone, and nothing is deleted until you confirm. The Recycle Bin and your own files are never touched.", 13, "FgDim"));
        var tools = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        _cleanRescan = (TapBorder)Pill("\uE72C", AgainLabel, "Look again", () => { if (_cleanStop != null) _cleanStop.Cancel(); else ScanDisk(); });
        tools.Children.Add(_cleanRescan);
        if (!Elevation.IsAdmin && Elevation.CanElevate) tools.Children.Add(Pill("\uE7EF", "Include system folders (administrator)", "Restarts DeskTune with administrator rights, to see and clean Windows' own folders.", () => { if (!_working && Elevation.RestartAsAdmin(Cleanup.RestartArgs(_cleanTicks))) Close(); }));
        page.Children.Add(tools);
        if (!Elevation.IsAdmin)
            page.Children.Add(Wrapped(Elevation.CanElevate ? "Some of these are Windows' own folders: cleaning them needs administrator rights, and Windows won't even give the size of some without it."
                                                          : "Some of these are Windows' own folders: only an administrator account can clean them.", 12, "FgFaint"));
        _cleanList = new StackPanel { Margin = new Thickness(0, 10, 0, 0) }; page.Children.Add(_cleanList);
        var scroll = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(28, 0, 28, 0), PanningMode = PanningMode.VerticalOnly, PanningDeceleration = 0.004 };
        Wheel.Attach(scroll); _cleanBody.Children.Add(scroll);

        var foot = new Border { Padding = new Thickness(28, 10, 28, 12), BorderThickness = new Thickness(0, 1, 0, 0) }; Grid.SetRow(foot, 1);
        foot.SetResourceReference(Border.BackgroundProperty, "BarBg"); foot.SetResourceReference(Border.BorderBrushProperty, "BarLine");
        var fg = new Grid(); fg.ColumnDefinitions.Add(new ColumnDefinition()); fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _cleanStatus = Wrapped("", 13, "FgDim"); _cleanStatus.VerticalAlignment = VerticalAlignment.Center; _cleanStatus.Margin = new Thickness(0, 0, 12, 0); fg.Children.Add(_cleanStatus);
        _cleanDeleteText = Text("", 15, "OnAccent", FontWeights.SemiBold); _cleanDeleteText.VerticalAlignment = VerticalAlignment.Center;
        _cleanDelete = new TapBorder(); Button(_cleanDelete, "", false, AskDelete); Accent(_cleanDelete); _cleanDelete.Child = _cleanDeleteText;
        Grid.SetColumn(_cleanDelete, 1); fg.Children.Add(_cleanDelete);
        foot.Child = fg; _cleanBody.Children.Add(foot);
        UpdateCleanBar();
        if (scan) ScanDisk();
    }

    private void CloseCleanup()
    {
        if (_clean == null || _working) return;
        _cleanStop?.Cancel(); _cleanStop = null;
        var root = (Grid)Content; root.Children.Remove(_clean); _clean = null; _ask = null; _scans = new();
        foreach (UIElement c in root.Children) c.Visibility = Visibility.Visible;
        ShowReverted();   // the "turned back on" bar is only there when something was
    }

    private void ScanDisk(string? after = null)
    {
        var stop = _cleanStop = new CancellationTokenSource();
        _scans = new(); _cleanList.Children.Clear(); PillLabel(_cleanRescan, StopLabel); UpdateCleanBar();
        _cleanStatus.Text = after ?? "Looking…";
        Task.Run(() =>
        {
            var keep = Cleanup.Protected(); var found = new List<CleanScan>();
            foreach (var c in Cleanup.Categories())
            {
                if (after == null) Dispatcher.BeginInvoke(() => { if (_cleanStop == stop && !stop.IsCancellationRequested) _cleanStatus.Text = $"Looking at {c.Title.ToLowerInvariant().Replace("windows", "Windows")}…"; });
                found.Add(Cleanup.Scan(c, Elevation.IsAdmin, keep, stop.Token));
            }
            return found;
        }, stop.Token).ContinueWith(r => Dispatcher.Invoke(() =>
        {
            if (_cleanStop != stop) return;   // left the page, or started again
            _cleanStop = null; PillLabel(_cleanRescan, AgainLabel);
            if (r.IsCanceled) { _cleanStatus.Text = "Stopped."; return; }
            if (r.Exception != null) { _cleanStatus.Text = "Couldn't look: " + r.Exception.InnerException?.Message; return; }
            ShowScans(r.Result);
            _cleanStatus.Text = after ?? "Nothing has been deleted. Tick what you want gone.";
        }));
    }

    private static void PillLabel(Border pill, string label)
    {
        ((TextBlock)((StackPanel)pill.Child).Children[1]).Text = label;
        System.Windows.Automation.AutomationProperties.SetName(pill, label);
    }

    internal void ShowScans(List<CleanScan> scans)
    {
        _scans = scans; _cleanList.Children.Clear();
        foreach (var s in scans) _cleanList.Children.Add(CleanCard(s));
        UpdateCleanBar();
    }

    private bool Ticked(CleanScan s) => s.Files.Count > 0 && s.Busy == null && _cleanTicks.GetValueOrDefault(s.Category.Id, s.Category.Ticked);

    private Border CleanCard(CleanScan s)
    {
        bool can = s.Files.Count > 0 && s.Busy == null;
        var sw = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = Ticked(s), IsHitTestVisible = false, Focusable = false, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), LayoutTransform = new ScaleTransform(1.25, 1.25) };
        var g = new Grid { Margin = new Thickness(0, 12, 16, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(sw);
        var text = new StackPanel(); Grid.SetColumn(text, 1); g.Children.Add(text);
        var head = new DockPanel();
        var shown = s.Files.Count > 0 ? s.Files : s.AdminFiles;
        var size = Text(shown.Count > 0 ? $"{Cleanup.SizeText(shown.Sum(f => f.Size))}  ·  {Count(shown.Count)}" : s.Closed > 0 ? "size unknown" : "nothing to delete", 13, "Accent", FontWeights.SemiBold);
        size.Margin = new Thickness(12, 0, 0, 0); DockPanel.SetDock(size, Dock.Right); head.Children.Add(size);
        head.Children.Add(Wrapped(s.Category.Title, 15, "Fg")); text.Children.Add(head);
        text.Children.Add(Wrapped(s.Category.What, 12.5, "FgDim"));
        void Note(string n) => text.Children.Add(Wrapped(n, 11.5, "FgFaint"));
        if (s.Busy != null) Note("Left alone for now: " + s.Busy);
        if (s.AdminFiles.Count > 0) Note(s.Files.Count > 0 ? $"Another {Cleanup.SizeText(s.AdminFiles.Sum(f => f.Size))} in {Count(s.AdminFiles.Count)} needs administrator rights." : "Needs administrator rights to delete.");
        if (s.Closed > 0) Note(Elevation.IsAdmin ? "Windows didn't let DeskTune look in part of this." : s.Files.Count + s.AdminFiles.Count > 0 ? "Part of this can only be looked at with administrator rights." : "Needs administrator rights even to see the size.");
        if (s.Recent > 0) Note($"{Count(s.Recent)} newer than a day left alone.");

        var tap = new TapBorder { Child = g, Background = Brushes.Transparent, CornerRadius = new CornerRadius(12), Cursor = can ? Cursors.Hand : Cursors.Arrow };
        var inside = new StackPanel(); inside.Children.Add(tap);
        var card = new Border { Child = inside, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 8), BorderThickness = new Thickness(1), Opacity = can || s.AdminFiles.Count > 0 ? 1 : 0.6 };
        void Paint() { bool on = sw.IsChecked == true; card.SetResourceReference(Border.BackgroundProperty, on ? "Select" : "Card"); card.SetResourceReference(Border.BorderBrushProperty, on ? "SelectLine" : "CardLine"); }
        void Flip() { if (_working) return; sw.IsChecked = sw.IsChecked != true; _cleanTicks[s.Category.Id] = sw.IsChecked == true; Paint(); UpdateCleanBar(); }
        Paint();
        A11y.Switch(tap, $"Delete {s.Category.Title}, {size.Text}", () => sw.IsChecked == true, can ? Flip : null, s.Category.What);
        if (can) tap.MouseLeftButtonUp += (_, _) => Flip();

        if (s.Files.Count + s.AdminFiles.Count > 0)
        {
            var more = new StackPanel { Margin = new Thickness(78, -12, 16, 8) }; inside.Children.Add(more);
            var link = Link("Show files"); link.HorizontalAlignment = HorizontalAlignment.Left; more.Children.Add(link);
            ListBox? files = null;
            void Toggle()
            {
                if (files == null)
                {
                    files = new ListBox { MaxHeight = 260, Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 12, Visibility = Visibility.Collapsed,
                        ItemsSource = s.Files.Concat(s.AdminFiles).OrderByDescending(f => f.Size).Select(f => $"{Cleanup.SizeText(f.Size),10}   {f.Path}").ToList() };
                    files.SetResourceReference(Control.ForegroundProperty, "FgDim");
                    ScrollViewer.SetPanningMode(files, PanningMode.VerticalOnly);
                    more.Children.Add(files);
                }
                bool show = files.Visibility != Visibility.Visible;
                files.Visibility = show ? Visibility.Visible : Visibility.Collapsed; link.Text = show ? "Hide files" : "Show files";
            }
            link.MouseLeftButtonUp += (_, _) => Toggle();
            A11y.Button(link, "Show files in " + s.Category.Title, Toggle);
        }
        return card;
    }

    private static string Count(int n) => n == 1 ? "1 file" : $"{n:N0} files";

    private void UpdateCleanBar()
    {
        var chosen = _scans.Where(Ticked).ToList(); bool any = chosen.Count > 0 && !_working;
        _cleanDeleteText.Text = chosen.Count == 0 ? "Delete" : "Delete " + Cleanup.SizeText(chosen.Sum(s => s.Files.Sum(f => f.Size)));
        _cleanDelete.Opacity = any ? 1 : 0.4; _cleanDelete.IsHitTestVisible = any; _cleanDelete.IsEnabled = any;
    }

    private void Accent(TapBorder b) { b.SetResourceReference(Border.BackgroundProperty, "Accent"); b.SetResourceReference(Border.BorderBrushProperty, "Accent"); }

    /// The last step before anything is deleted, drawn over the page (no second window). Cancel has the keyboard, so Enter and Esc both cancel.
    internal void AskDelete()
    {
        var chosen = _scans.Where(Ticked).ToList();
        if (chosen.Count == 0 || _working || _ask != null) return;
        int n = chosen.Sum(s => s.Files.Count); long bytes = chosen.Sum(s => s.Files.Sum(f => f.Size));
        var box = new StackPanel();
        box.Children.Add(Wrapped($"Delete {Count(n)} ({Cleanup.SizeText(bytes)})?", 20, "Fg"));
        foreach (var s in chosen) box.Children.Add(Wrapped($"•  {s.Category.Title}: {Count(s.Files.Count)}, {Cleanup.SizeText(s.Files.Sum(f => f.Size))}", 13.5, "Fg"));
        box.Children.Add(Wrapped("This can't be undone. The files don't go to the Recycle Bin. Files in use or changed since the scan are skipped.", 13, "FgDim"));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new TapBorder(); Button(cancel, "Cancel", false, CloseAsk); cancel.Margin = new Thickness(0, 0, 10, 0); Accent(cancel); ((TextBlock)cancel.Child).SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
        var yes = new TapBorder(); Button(yes, "Delete for good", false, () => { CloseAsk(); DeleteChosen(chosen); });
        buttons.Children.Add(cancel); buttons.Children.Add(yes); box.Children.Add(buttons);
        var card = new Border { Child = new ScrollViewer { Content = box, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, CornerRadius = new CornerRadius(14), Padding = new Thickness(24, 20, 24, 20), Margin = new Thickness(24), MaxWidth = 520, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        card.SetResourceReference(Border.BackgroundProperty, "MenuBg"); card.SetResourceReference(Border.BorderBrushProperty, "CardLine");
        var veil = new Grid { Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)) }; veil.Children.Add(card);
        KeyboardNavigation.SetTabNavigation(veil, KeyboardNavigationMode.Cycle); KeyboardNavigation.SetDirectionalNavigation(veil, KeyboardNavigationMode.Cycle);
        veil.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseAsk(); } };
        _ask = veil; _cleanBody.IsEnabled = false; _clean!.Children.Add(veil);
        Dispatcher.BeginInvoke(() => Keyboard.Focus(cancel), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void CloseAsk()
    {
        if (_ask == null) return;
        _clean!.Children.Remove(_ask); _ask = null; _cleanBody.IsEnabled = true;
    }

    private void DeleteChosen(List<CleanScan> chosen)
    {
        if (_working) return;
        _working = true; _busy = true; _cleanStatus.Text = "Deleting… If you close DeskTune now, it closes when this is done."; _cleanList.IsEnabled = false; UpdateCleanBar();   // _working: closing and updating wait for it
        Task.Run(() => Cleanup.Delete(chosen, Elevation.IsAdmin, Cleanup.Protected())).ContinueWith(r => Dispatcher.Invoke(() =>
        {
            _working = false; _busy = false;
            if (_closeAfter) { Close(); return; }
            _cleanList.IsEnabled = true;
            string done = r.Exception != null ? "Something went wrong: " + r.Exception.InnerException?.Message
                : $"Freed {Cleanup.SizeText(r.Result.Freed)}: {Count(r.Result.Deleted)} deleted" + (r.Result.Skipped > 0 ? $", {r.Result.Skipped:N0} skipped (in use or changed)." : ".") + string.Concat(r.Result.Busy.Select(b => " " + b));
            ScanDisk(done);
        }));
    }

    private static TextBlock Wrapped(string s, double size, string brush)
    { var t = Text(s, size, brush); t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(0, 3, 0, 0); return t; }
}
