using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskDrawer;

/// One thing Properties is about: a row of the list, or a bare folder (current folder, drive tile, sidebar).
internal sealed record PropItem(string Path, string Name, bool IsDir, long Size = 0, DateTime Modified = default, string? Origin = null)
{
    public static PropItem From(FileEntry e) => new(e.FullPath, e.Name, e.IsDir, e.Size, e.Modified, e.Origin);
    public static PropItem Folder(string path)
    {
        if (path.Length == 2 && path[1] == ':') path += "\\";
        string name = Mtp.Is(path) ? Mtp.Leaf(path) : Places.Is(path) ? Places.Title(path) : System.IO.Path.GetFileName(path.TrimEnd('\\'));
        return new(path, string.IsNullOrEmpty(name) ? path : name, true);
    }
}

/// Running totals of a folder count: written by the counting thread, read by the window.
internal sealed class Totals { public long Size, OnDisk, Files, Folders, Online; public volatile bool Partial, Done; }

/// Adds up what is inside folders from the directory listing alone: no file is opened, so an online-only OneDrive file is never downloaded,
/// and junctions and symlinks are not followed (OneDrive's own folders are not links and are).
internal static class DiskCount
{
    internal const int Offline = 0x1000, RecallOnOpen = 0x40000, RecallOnData = 0x400000, OnlineMask = Offline | RecallOnOpen | RecallOnData;
    private const int DirAttr = 0x10, Reparse = 0x400, Sparse = 0x200, Compressed = 0x800;
    private const uint NameSurrogate = 0x20000000;   // the reparse tag bit of junctions and symlinks

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public int Attributes; public uint C0, C1, A0, A1, W0, W1, SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Short;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr FindFirstFileExW(string name, int level, out FindData data, int op, IntPtr filter, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool FindNextFileW(IntPtr h, out FindData data);
    [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetCompressedFileSizeW(string name, out uint high);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint free, out uint total);

    internal static string Long(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p : p.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + p[2..] : @"\\?\" + p;

    internal static long Cluster(string path)
    {
        string root = Reach.RootOf(path);
        return root.Length > 0 && GetDiskFreeSpaceW(root, out uint spc, out uint bps, out _, out _) && spc > 0 && bps > 0 ? (long)spc * bps : 4096;
    }

    /// What one file takes on the disk. Online-only: nothing, and it is not asked.
    internal static long OnDisk(string path, long size, int attributes, long cluster)
    {
        if ((attributes & OnlineMask) != 0) return 0;
        if ((attributes & (Sparse | Compressed)) != 0)
        {
            uint low = GetCompressedFileSizeW(Long(path), out uint high);
            if (low != uint.MaxValue || Marshal.GetLastWin32Error() == 0) size = ((long)high << 32) | low;
        }
        return (size + cluster - 1) / cluster * cluster;
    }

    internal static void Walk(string folder, long cluster, Totals t, CancellationToken ct)
    {
        var todo = new Stack<string>(); todo.Push(folder.TrimEnd('\\'));
        while (todo.Count > 0 && !ct.IsCancellationRequested)
        {
            string dir = todo.Pop();
            IntPtr h = FindFirstFileExW(Long(dir) + @"\*", 1 /* no short names */, out var d, 0, IntPtr.Zero, 2 /* large fetch */);
            if (h == new IntPtr(-1)) { if (Marshal.GetLastWin32Error() != 2) t.Partial = true; continue; }
            try
            {
                do
                {
                    if (d.Name is "." or "..") continue;
                    if ((d.Attributes & DirAttr) != 0)
                    {
                        t.Folders++;
                        if ((d.Attributes & Reparse) == 0 || (d.Tag & NameSurrogate) == 0) todo.Push(dir + "\\" + d.Name);
                        continue;
                    }
                    long size = ((long)d.SizeHigh << 32) | d.SizeLow;
                    t.Files++; t.Size += size;
                    if ((d.Attributes & OnlineMask) != 0) t.Online++; else t.OnDisk += OnDisk(dir + "\\" + d.Name, size, d.Attributes, cluster);
                }
                while (!ct.IsCancellationRequested && FindNextFileW(h, out d));
            }
            finally { FindClose(h); }
        }
    }
}

/// DeskDrawer's own Properties window. It opens already laid out: every row is there from the start and the slow values (folder sizes, a slow disk)
/// fill into it. Nothing on it asks a disk on the window's own thread, except a rename.
internal sealed partial class PropertiesWindow : Window
{
    internal enum Kind { Disk, Drive, Phone, Bin, BinRoot, Net }

    private sealed class Facts
    {
        public ImageSource? Icon; public string? Name, Type, OpensWith, Target, Error, FileSystem, Location, Contains;
        public long Size = -1, OnDisk = -1, Total, Free; public int Attributes; public DateTime Created, Modified, Accessed;
        public bool? ReadOnly, Hidden; public bool TargetOk;
    }

    private readonly MainWindow _main; private readonly List<PropItem> _items; private readonly Kind _kind;
    internal string ItemsKey => KeyOf(_items);   // follows a rename
    private static string KeyOf(List<PropItem> items) => string.Join("|", items.Select(i => i.Path));
    private readonly Dictionary<string, TextBlock> _values = new();
    private readonly TextBox _name; private readonly Image _icon; private readonly TextBlock _status;
    private readonly Grid _grid = new();
    private CheckBox? _readOnly, _hidden; private bool? _wasReadOnly, _wasHidden;
    private TapBorder? _apply; private TapText? _openTarget; private Border? _bar, _barFill;
    private readonly CancellationTokenSource _cts = new(); private DispatcherTimer? _tick; private Totals? _totals;
    private string _target = ""; private bool _busy, _choosing;
    private CancellationTokenSource? _count;   // the folder count alone: an eject or a rename stops it, the window stays usable
    internal Task Filled { get; private set; } = Task.CompletedTask;
    private static readonly List<(string Root, CancellationTokenSource Cts, Totals T)> Counting = new();

    private bool Single => _items.Count == 1;
    private PropItem First => _items[0];
    private bool CanRename => Single && _kind == Kind.Disk && Path.GetDirectoryName(First.Path) != null && !(First.Path.StartsWith(@"\\", StringComparison.Ordinal) && First.Path.TrimEnd('\\').Count(c => c == '\\') < 4);
    private bool HasOpensWith => Single && _kind == Kind.Disk && !First.IsDir && Path.GetExtension(First.Name).ToLowerInvariant() is not (".exe" or ".lnk" or ".msi" or ".bat" or ".cmd" or ".com" or ".scr");
    private bool IsShortcut => Single && _kind == Kind.Disk && !First.IsDir && Path.GetExtension(First.Name).Equals(".lnk", StringComparison.OrdinalIgnoreCase);

    /// Opens Properties for these items. The values are asked first, on another thread; a disk that takes longer than a quarter of a second
    /// gets the window at once with its rows waiting, so nothing hangs.
    public static async void Open(MainWindow main, List<PropItem> items)
    {
        if (items.Count == 0) return;
        try
        {
            string key = KeyOf(items);
            if (main.OwnedWindows.OfType<PropertiesWindow>().FirstOrDefault(w => w.ItemsKey == key) is { } open) { open.Activate(); return; }
            var win = new PropertiesWindow(main, items);
            win.Filled = win.LoadAsync();
            await Task.WhenAny(win.Filled, Task.Delay(250));
            if (!main.IsVisible) { win._cts.Cancel(); return; }
            win.Show();
        }
        catch (Exception ex) { main.Say(ex.Message); }
    }

    internal static Kind KindOf(string path)
    {
        if (Mtp.Is(path)) return Kind.Phone;
        if (Places.IsBin(path)) return Places.IsBinItem(path) ? Kind.Bin : Kind.BinRoot;
        if (Places.IsNet(path)) return Kind.Net;
        return path.Length == 3 && path[1] == ':' && path[2] == '\\' ? Kind.Drive : Kind.Disk;
    }

    private PropertiesWindow(MainWindow main, List<PropItem> items)
    {
        _main = main; _items = items;
        _kind = KindOf(items[0].Path);
        if (items.Count > 1 && _kind == Kind.Drive) _kind = Kind.Disk;
        string title = Single ? First.Name : $"{items.Count:N0} items";
        Title = title + " - Properties"; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); SetResourceReference(BackgroundProperty, "MenuBg"); SetResourceReference(ForegroundProperty, "Fg");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = main;
        SourceInitialized += (_, _) => { int dark = Theme.IsLight ? 0 : 1; Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); };

        var root = new DockPanel { Width = 470, Margin = new Thickness(22, 20, 22, 18) };

        // header: icon and name
        var head = new Grid { Margin = new Thickness(0, 0, 0, 14) }; DockPanel.SetDock(head, Dock.Top);
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) }); head.ColumnDefinitions.Add(new ColumnDefinition());
        _icon = new Image { Width = 36, Height = 36 }; RenderOptions.SetBitmapScalingMode(_icon, BitmapScalingMode.HighQuality);
        var tile = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, Child = _icon };
        tile.SetResourceReference(Border.BackgroundProperty, "Card"); head.Children.Add(tile);
        _name = new TextBox { Text = title, FontSize = 16, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, IsReadOnly = !CanRename, Style = (Style)Application.Current.FindResource("Field"), Margin = new Thickness(0), Padding = new Thickness(10, 0, 10, 0) };
        if (!CanRename) { _name.Style = null; _name.BorderThickness = new Thickness(0); _name.Background = Brushes.Transparent; _name.FontWeight = FontWeights.SemiBold; _name.SetResourceReference(ForegroundProperty, "Fg"); }
        System.Windows.Automation.AutomationProperties.SetName(_name, "Name");
        _name.TextChanged += (_, _) => Changed();
        Grid.SetColumn(_name, 1); head.Children.Add(_name); root.Children.Add(head);

        // footer: status line, links, buttons
        var foot = new StackPanel(); DockPanel.SetDock(foot, Dock.Bottom);
        _status = Text("", 12.5, "FgDim"); _status.Height = 20; _status.Margin = new Thickness(0, 8, 0, 4); foot.Children.Add(_status);
        var links = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        links.Children.Add(Link("Copy path", CopyPath));
        if (Single && _kind is Kind.Disk or Kind.Drive) links.Children.Add(Link("Security, sharing and more (Windows)", () => ShellOps.Properties(First.Path, new WindowInteropHelper(this).Handle)));
        foot.Children.Add(links);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bool editable = _kind == Kind.Disk;
        if (editable) { _apply = Button("Apply", false, () => _ = ApplyAsync(close: false)); buttons.Children.Add(_apply); buttons.Children.Add(Button("Cancel", false, Close)); }
        buttons.Children.Add(Button(editable ? "OK" : "Close", true, () => _ = ApplyAsync(close: true)));
        foot.Children.Add(buttons); root.Children.Add(foot);

        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) }); _grid.ColumnDefinitions.Add(new ColumnDefinition());
        BuildRows();
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _grid, Focusable = false });
        if (A11y.TextScale >= 1.01) root.LayoutTransform = new ScaleTransform(A11y.TextScale, A11y.TextScale);
        Content = root;
        Changed();

        PreviewKeyDown += Keys;
        Loaded += (_, _) => { SizeToContent = SizeToContent.Manual; ScreenFit.Apply(this); if (CanRename) SelectStem(); else Keyboard.Focus(_name); };
        DependencyPropertyChangedEventHandler hidden = (_, e) => { if (e.NewValue is false) Close(); };   // DeskDrawer went to the background
        main.IsVisibleChanged += hidden;
        Closed += (_, _) => { main.IsVisibleChanged -= hidden; _cts.Cancel(); _tick?.Stop(); };
    }

    private void SelectStem()
    {
        _name.Focus(); int dot = First.IsDir ? -1 : _name.Text.LastIndexOf('.');
        _name.Select(0, dot > 0 ? dot : _name.Text.Length);
    }

    // ---------- rows ----------

    private void BuildRows()
    {
        bool anyDir = _items.Any(i => i.IsDir);
        switch (_kind)
        {
            case Kind.Drive: Row("Type"); Row("File system"); Line(); Row("Used"); Row("Free"); Row("Capacity"); Bar(); break;
            case Kind.Bin:
                Row("Type"); Row(Single ? "Original location" : "Location"); Row("Size"); if (Single) Row("Deleted"); else Row("Contains"); break;
            case Kind.BinRoot: Row("Type"); Row("Contains"); Row("Size"); break;
            case Kind.Net: Row("Type"); Row("Path"); break;
            case Kind.Phone:
                Row("Type"); Row("Location");
                if (Single && First.IsDir && First.Path.IndexOf('\\') < 0) { Line(); Row("Used"); Row("Free"); Row("Capacity"); Bar(); break; }   // the phone itself
                if (!anyDir || !Single) Row("Size");
                if (anyDir) Row("Contains");
                if (Single && !First.IsDir) Row("Modified");
                break;
            default:
                Row("Type"); if (HasOpensWith) Row("Opens with", "Change", Change);
                Row("Location"); Row("Size"); Row("Size on disk"); if (anyDir || !Single) Row("Contains");
                if (IsShortcut) { _openTarget = Row("Target", "Open target location", OpenTarget); if (_openTarget != null) _openTarget.IsEnabled = false; }
                if (Single) { Line(); Row("Created"); Row("Modified"); Row("Accessed"); }
                Line(); Attributes(anyDir);
                break;
        }
    }

    private int AddRow() { _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); return _grid.RowDefinitions.Count - 1; }

    private TapText? Row(string label, string? link = null, Action? act = null)
    {
        int r = AddRow();
        var l = Text(label, 13, "FgDim"); l.Margin = new Thickness(0, 4, 8, 4); Grid.SetRow(l, r); _grid.Children.Add(l);
        var v = Text("…", 13, "Fg"); v.Margin = new Thickness(0, 4, 0, 4); v.VerticalAlignment = VerticalAlignment.Center; _values[label] = v;
        System.Windows.Automation.AutomationProperties.SetName(v, label);
        if (link == null) { Grid.SetRow(v, r); Grid.SetColumn(v, 1); _grid.Children.Add(v); return null; }
        var cell = new DockPanel(); var t = Link(link, act!); t.Margin = new Thickness(10, 4, 0, 4); DockPanel.SetDock(t, Dock.Right); cell.Children.Add(t); cell.Children.Add(v);
        Grid.SetRow(cell, r); Grid.SetColumn(cell, 1); _grid.Children.Add(cell); return t;
    }

    private void Line()
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, 7, 0, 7) }; b.SetResourceReference(Border.BackgroundProperty, "CardLine");
        Grid.SetRow(b, AddRow()); Grid.SetColumnSpan(b, 2); _grid.Children.Add(b);
    }

    private void Bar()
    {
        _barFill = new Border { CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 }; _barFill.SetResourceReference(Border.BackgroundProperty, "Accent");
        _bar = new Border { Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 6, 0, 4), Child = _barFill }; _bar.SetResourceReference(Border.BackgroundProperty, "CardLine");
        Grid.SetRow(_bar, AddRow()); Grid.SetColumnSpan(_bar, 2); _grid.Children.Add(_bar);
    }

    private void Attributes(bool anyDir)
    {
        int r = AddRow();
        var l = Text("Attributes", 13, "FgDim"); l.Margin = new Thickness(0, 4, 8, 4); Grid.SetRow(l, r); _grid.Children.Add(l);
        var sp = new WrapPanel();
        CheckBox Box(string text)
        {
            var c = new CheckBox { Content = text, IsEnabled = false, Margin = new Thickness(0, 4, 18, 4) };
            c.SetResourceReference(ForegroundProperty, "Fg"); c.Click += (_, _) => Changed(); sp.Children.Add(c); return c;
        }
        // read-only on a folder means nothing to Windows, and what is inside a folder is never changed: files only
        if (_items.Any(i => !i.IsDir)) _readOnly = Box(anyDir ? "Read-only (files only)" : "Read-only");
        _hidden = Box("Hidden");
        Grid.SetRow(sp, r); Grid.SetColumn(sp, 1); _grid.Children.Add(sp);
    }

    private static TextBlock Text(string text, double size, string brush, FontWeight? w = null)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = w ?? FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush); return t;
    }

    private static TapText Link(string text, Action act)
    {
        var t = A11y.Button(new TapText { Text = text, FontSize = 12.5, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 18, 0), Background = Brushes.Transparent, TextDecorations = System.Windows.TextDecorations.Underline }, null, act);
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
        t.MouseLeftButtonUp += (_, _) => act(); return t;
    }

    private static TapBorder Button(string text, bool primary, Action click)
    {
        var t = Text(text, 13.5, primary ? "OnAccent" : "Fg", primary ? FontWeights.SemiBold : FontWeights.Normal); t.HorizontalAlignment = HorizontalAlignment.Center;
        var b = A11y.Button(new TapBorder { MinWidth = 88, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(10), Margin = new Thickness(8, 0, 0, 0), Child = t, Cursor = Cursors.Hand }, text, click);
        b.SetResourceReference(Border.BackgroundProperty, primary ? "Accent" : "Card");
        b.MouseLeftButtonUp += (_, _) => click(); return b;
    }

    private void Set(string row, string? value)
    {
        if (!_values.TryGetValue(row, out var t)) return;
        t.Text = string.IsNullOrEmpty(value) ? "-" : value; t.ToolTip = string.IsNullOrEmpty(value) ? null : value;
    }
    internal string Value(string row) => _values.TryGetValue(row, out var t) ? t.Text : "";

    // ---------- loading ----------

    private async Task LoadAsync()
    {
        var done = new TaskCompletionSource<Facts>();
        var th = new Thread(() =>
        {
            try { done.SetResult(Gather()); }
            catch (Exception ex) { done.SetResult(new Facts { Error = ex.Message }); }
        }) { IsBackground = true, Name = "DeskDrawer properties" };
        th.SetApartmentState(ApartmentState.STA); th.Start();
        var f = await done.Task;
        if (_cts.IsCancellationRequested) return;
        Fill(f);
    }

    private static string Size(long b) => b < 1024 ? $"{b:N0} bytes" : $"{FileEntry.FormatSize(b)} ({b:N0} bytes)";
    private static string Date(DateTime d) => d == default || d.Year < 1700 ? "" : d.ToString("g");
    private static string N(long n, string one) => $"{n:N0} {one}{(n == 1 ? "" : "s")}";

    /// The picture and type Windows gives this kind of file, from its name alone: no disk, no download.
    private static (ImageSource? Icon, string Type) ByName(string name, bool dir)
    {
        var fi = new Native.SHFILEINFO();
        Native.SHGetFileInfo(dir ? "folder" : name, dir ? 0x10u : 0x80u, ref fi, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_TYPENAME | Native.SHGFI_USEFILEATTRIBUTES);
        return (FromHandle(fi.hIcon), fi.szTypeName ?? "");
    }
    private static ImageSource? FromHandle(IntPtr h)
    {
        if (h == IntPtr.Zero) return null;
        try { var bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions()); bs.Freeze(); return bs; }
        finally { Native.DestroyIcon(h); }
    }

    private static string CommonType(IEnumerable<PropItem> items)
    {
        var kinds = items.Select(i => (i.IsDir, Ext: i.IsDir ? "" : Path.GetExtension(i.Name).ToLowerInvariant())).Distinct().Take(2).ToList();
        return kinds.Count == 1 ? "All " + ByName("x" + kinds[0].Ext, kinds[0].IsDir).Type : "Several types";
    }

    private Facts Gather()
    {
        var f = new Facts(); var p = First.Path;
        if (_kind == Kind.Disk)
        {
            var parents = _items.Select(i => Path.GetDirectoryName(i.Path) ?? i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
            f.Location = parents.Count == 1 ? parents[0] : "Several places";
            if (!Single)
            {
                f.Type = CommonType(_items);
                var attrs = new List<(int A, bool Dir)>();
                foreach (var i in _items) try { attrs.Add(((int)File.GetAttributes(i.Path), i.IsDir)); } catch { }
                (f.ReadOnly, f.Hidden) = (Common(attrs.Where(a => !a.Dir).Select(a => (a.A & 1) != 0)), Common(attrs.Select(a => (a.A & 2) != 0)));
                return f;
            }
            FileSystemInfo info = First.IsDir ? new DirectoryInfo(p) : new FileInfo(p);
            f.Attributes = (int)info.Attributes;
            if (f.Attributes == -1) throw new FileNotFoundException("It isn't there any more");
            f.Created = info.CreationTime; f.Modified = info.LastWriteTime; f.Accessed = info.LastAccessTime;
            f.ReadOnly = (f.Attributes & 1) != 0; f.Hidden = (f.Attributes & 2) != 0;
            bool online = (f.Attributes & DiskCount.OnlineMask) != 0, link = (f.Attributes & 0x400) != 0 && info.LinkTarget != null;
            (f.Icon, f.Type) = ByName(First.Name, First.IsDir);
            if (info is FileInfo file) { f.Size = file.Length; f.OnDisk = DiskCount.OnDisk(p, f.Size, f.Attributes, DiskCount.Cluster(p)); }
            if (!online) f.Icon = Thumbs.Get(p, 64, 0x4 /* the icon, never a thumbnail */) ?? f.Icon;
            if (link) { f.Type = First.IsDir ? "Link to a folder" : "Link to a file"; f.Contains = "Not counted (a link to " + info.LinkTarget + ")"; }
            if (HasOpensWith) f.OpensWith = AppFor(Path.GetExtension(First.Name));
            if (IsShortcut)
            {
                if (online) f.Target = "Online only: not downloaded";
                else
                {
                    try { dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!; f.Target = (string)sh.CreateShortcut(p).TargetPath; } catch { }
                    if (string.IsNullOrEmpty(f.Target)) f.Target = "A Store app or special item";
                    else f.TargetOk = !f.Target.StartsWith(@"\\", StringComparison.Ordinal) ? File.Exists(f.Target) || Directory.Exists(f.Target) : true;   // a network target is only asked when followed
                }
            }
        }
        else if (_kind == Kind.Drive)
        {
            var fi = new Native.SHFILEINFO();
            Native.SHGetFileInfo(p, 0, ref fi, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_TYPENAME | Native.SHGFI_DISPLAYNAME);
            f.Icon = FromHandle(fi.hIcon); f.Name = fi.szDisplayName; f.Type = fi.szTypeName;
            var d = new DriveInfo(p);
            if (d.IsReady) { f.FileSystem = d.DriveFormat; f.Total = d.TotalSize; f.Free = d.TotalFreeSpace; }
            else f.Error = "The drive isn't ready";
        }
        else if (_kind == Kind.Phone)
        {
            string shown = "This PC\\" + p[Mtp.Tag.Length..];
            (f.Icon, f.Type) = ByName(First.Name, First.IsDir);
            if (Single)
            {
                f.Location = Mtp.Parent(p) is { } up && up.Length > Mtp.Tag.Length ? "This PC\\" + up[Mtp.Tag.Length..] : "This PC";
                if (First.IsDir && p.IndexOf('\\') < 0) { f.Type = "Phone"; (f.Free, f.Total) = Mtp.Space(p[Mtp.Tag.Length..]); }
                else if (First.IsDir) { var list = Mtp.Read(p); f.Contains = $"{N(list.Count(x => !x.IsDir), "file")}, {N(list.Count(x => x.IsDir), "folder")} (directly inside)"; }
                else { f.Size = First.Size; f.Modified = First.Modified; }
            }
            else Summary(f, CommonType(_items), Mtp.Parent(p) is { } up2 && up2.Length > Mtp.Tag.Length ? "This PC\\" + up2[Mtp.Tag.Length..] : shown);
        }
        else if (_kind == Kind.Bin)
        {
            (f.Icon, f.Type) = ByName(First.Name, First.IsDir);
            if (Single) { f.Location = First.Origin; f.Size = First.Size; }
            else Summary(f, CommonType(_items), "Recycle Bin");
        }
        else if (_kind == Kind.BinRoot)
        {
            var rows = Places.BinItems();
            f.Type = "Recycle Bin"; f.Contains = $"{N(rows.Count(r => !r.IsDir), "file")}, {N(rows.Count(r => r.IsDir), "folder")}"; f.Size = rows.Sum(r => r.Size);
        }
        else   // the network, or a computer on it
        {
            string server = p[Places.NetTag.Length..];
            f.Type = server.Length == 0 ? "Network" : "Computer"; f.Location = server.Length == 0 ? "Network" : server;
            (f.Icon, _) = ByName("x", true);
        }
        return f;
    }

    private void Summary(Facts f, string type, string location)
    {
        f.Type = type; f.Location = location; f.Size = _items.Where(i => !i.IsDir).Sum(i => i.Size);
        f.Contains = $"{N(_items.Count(i => !i.IsDir), "file")}, {N(_items.Count(i => i.IsDir), "folder")} selected";
    }

    private static bool? Common(IEnumerable<bool> values) { var v = values.Distinct().Take(2).ToList(); return v.Count == 2 ? null : v.Count == 1 && v[0]; }

    private static string AppFor(string ext)
    {
        if (ext.Length < 2) return "Not set";
        var sb = new System.Text.StringBuilder(520); uint n = 520;
        return AssocQueryString(0, 4 /* ASSOCSTR_FRIENDLYAPPNAME */, ext, null, sb, ref n) == 0 && sb.Length > 0 ? sb.ToString() : "Not set";
    }
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int AssocQueryString(uint flags, int str, string assoc, string? extra, System.Text.StringBuilder output, ref uint len);

    private void Fill(Facts f)
    {
        if (f.Error != null) { _status.Text = f.Error; _status.ToolTip = f.Error; }
        if (f.Name is { Length: > 0 }) { _name.Text = f.Name; Title = f.Name + " - Properties"; }
        if (f.Icon != null) _icon.Source = f.Icon;
        else if (!Single) { var g = new TextBlock { Text = "\uE8C8", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }; g.SetResourceReference(TextBlock.ForegroundProperty, "Fg"); ((Border)_icon.Parent).Child = g; }
        foreach (var t in _values.Values) t.Text = "-";
        Set("Type", f.Type); Set("Opens with", f.OpensWith); Set("Location", f.Location); Set("Original location", f.Location); Set("Path", f.Location);
        Set("File system", f.FileSystem); Set("Contains", f.Contains); Set("Target", f.Target); _target = f.Target ?? "";
        Set("Created", Date(f.Created)); Set("Modified", Date(f.Modified)); Set("Accessed", Date(f.Accessed)); Set("Deleted", Date(First.Modified));
        // a phone gives no size for a folder: say what the figure leaves out
        if (f.Size >= 0) Set("Size", Size(f.Size) + (_kind == Kind.Phone && !Single && _items.Any(i => i.IsDir) ? " (files only)" : ""));
        if (f.OnDisk >= 0) Set("Size on disk", (f.Attributes & DiskCount.OnlineMask) != 0 ? "0 bytes (online only)" : Size(f.OnDisk));
        if (f.Total > 0)
        {
            Set("Used", Size(f.Total - f.Free)); Set("Free", Size(f.Free)); Set("Capacity", Size(f.Total));
            if (_bar != null) _barFill!.Width = 470.0 * Math.Clamp((f.Total - f.Free) / (double)f.Total, 0, 1);
        }
        if (_openTarget != null) _openTarget.IsEnabled = f.TargetOk;
        if (_hidden != null && f.Hidden.HasValue | !Single)
        {
            foreach (var (box, value) in new[] { (_readOnly, f.ReadOnly), (_hidden, f.Hidden) })
                if (box != null) { box.IsThreeState = value == null; box.IsChecked = value; box.IsEnabled = true; }
            (_wasReadOnly, _wasHidden) = (_readOnly?.IsChecked, _hidden.IsChecked);
        }
        // folders are counted after the window has its values: the figures grow in place
        if (_kind == Kind.Disk && f.Error == null && f.Contains == null && (!Single || First.IsDir)) Count();
        Changed();
    }

    // ---------- counting ----------

    private void Count()
    {
        var t = _totals = new Totals();
        Set("Size", "Counting…"); Set("Size on disk", "Counting…"); Set("Contains", "Counting…");
        var items = _items.ToList(); var count = _count = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token); var ct = count.Token;
        var th = new Thread(() =>
        {
            var roots = items.Where(i => i.IsDir).Select(i => (Reach.RootOf(i.Path), count, t)).ToList();
            lock (Counting) Counting.AddRange(roots);
            try
            {
                long cluster = DiskCount.Cluster(items[0].Path);
                foreach (var i in items)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var a = (int)File.GetAttributes(i.Path);
                        if (!i.IsDir)
                        {
                            long size = new FileInfo(i.Path).Length; t.Files++; t.Size += size;
                            if ((a & DiskCount.OnlineMask) != 0) t.Online++; else t.OnDisk += DiskCount.OnDisk(i.Path, size, a, cluster);
                            continue;
                        }
                        if (items.Count > 1) t.Folders++;   // a selected folder counts as one, as in File Explorer
                        if ((a & 0x400) != 0 && new DirectoryInfo(i.Path).LinkTarget != null) continue;
                        DiskCount.Walk(i.Path, cluster, t, ct);
                    }
                    catch { t.Partial = true; }
                }
            }
            finally { if (ct.IsCancellationRequested) t.Partial = true; t.Done = true; lock (Counting) Counting.RemoveAll(c => c.T == t); }
        }) { IsBackground = true, Name = "DeskDrawer properties count", Priority = ThreadPriority.BelowNormal };
        _tick?.Stop();
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _tick.Tick += (_, _) => ShowTotals(t);
        th.Start(); th.Join(30);   // a small folder is done before the window is drawn
        if (t.Done) ShowTotals(t); else _tick.Start();
    }

    private void ShowTotals(Totals t)
    {
        bool done = t.Done; if (done) _tick?.Stop();
        string more = done ? "" : " …", least = done && t.Partial ? "At least " : "";
        Set("Size", least + Size(t.Size) + more); Set("Size on disk", least + Size(t.OnDisk) + more);
        Set("Contains", $"{N(t.Files, "file")}, {N(t.Folders, "folder")}" + (t.Online > 0 ? $" ({t.Online:N0} online only)" : "") + more);
        if (done && t.Partial) _status.Text = "Some folders couldn't be read, so the totals are not complete";
    }

    internal bool Counted => _totals == null || _totals.Done;
    internal Totals? Result => _totals;

    /// A drive is being ejected: stop reading it (Windows refuses while a folder is open).
    internal static void StopUnder(string root)
    {
        List<(string Root, CancellationTokenSource Cts, Totals T)> mine;
        lock (Counting) mine = Counting.Where(c => c.Root.StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var c in mine) c.Cts.Cancel();
        SpinWait.SpinUntil(() => mine.All(c => c.T.Done), 2000);
    }

    // ---------- doing ----------

    private bool NameChanged => CanRename && _name.Text.Trim() is { Length: > 0 } n && n != First.Name;
    private bool BoxesChanged => _readOnly?.IsChecked != _wasReadOnly || _hidden?.IsChecked != _wasHidden;

    private void Changed()
    {
        if (_apply == null) return;
        bool can = NameChanged || BoxesChanged;
        _apply.IsEnabled = can; _apply.Opacity = can ? 1 : 0.45;
    }

    private void CopyPath()
    {
        string Shown(PropItem i) => _kind switch
        {
            Kind.Bin => Path.Combine(i.Origin ?? "", i.Name), Kind.Phone => "This PC\\" + i.Path[Mtp.Tag.Length..],
            Kind.Net => i.Path[Places.NetTag.Length..], Kind.BinRoot => "Recycle Bin", _ => i.Path,
        };
        try { Clipboard.SetText(string.Join("\r\n", _items.Select(i => "\"" + Shown(i) + "\""))); _status.Text = "Copied"; }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenTarget()
    {
        if (_openTarget is not { IsEnabled: true }) return;
        _main.ShowTarget(_target);
    }

    private async void Change()
    {
        if (_choosing) return;   // a second click while the apps are being listed would open a second chooser
        _choosing = true;
        try
        {
            string ext = Path.GetExtension(First.Name);
            if (ext.Length < 2) { _status.Text = "A file without an extension has no default app to change"; return; }
            var choices = await OpenWithApps.EnumerateAsync(ext);
            if (_cts.IsCancellationRequested) return;
            new OpenWithWindow(First.Path, choices, s => _status.Text = s, setOnly: true, done: () => Set("Opens with", AppFor(ext))) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _choosing = false; }
    }

    /// Renames and sets the two attributes. Only the selected items themselves are touched, never what is inside a folder.
    internal static int SetAttributes(IEnumerable<(string Path, bool IsDir)> items, bool? readOnly, bool? hidden, out string? error)
    {
        int failed = 0; error = null;
        foreach (var (path, isDir) in items)
            try
            {
                var a = File.GetAttributes(path); var n = a;
                if (readOnly is { } ro && !isDir) n = ro ? n | FileAttributes.ReadOnly : n & ~FileAttributes.ReadOnly;
                if (hidden is { } h) n = h ? n | FileAttributes.Hidden : n & ~FileAttributes.Hidden;
                if (n != a) File.SetAttributes(path, n == 0 ? FileAttributes.Normal : n);
            }
            catch (Exception ex) { failed++; error = ex.Message; }
        return failed;
    }

    internal async Task ApplyAsync(bool close)
    {
        if (_busy) return;
        if (_apply == null) { Close(); return; }
        _busy = true;
        try
        {
            var targets = _items.Select(i => (i.Path, i.IsDir)).ToList();
            if (NameChanged)
            {
                var old = First; string name = _name.Text.Trim();
                // Windows refuses to rename a folder while anything inside it is open: the count stops first and starts again afterwards
                var counting = _totals is { Done: false } ? _totals : null;
                if (counting != null) { _count!.Cancel(); await Task.Run(() => SpinWait.SpinUntil(() => counting.Done, 5000)); }
                string? now = _main.RenameOne(old.Path, old.IsDir, name, this);
                if (now != null)
                {
                    _items[0] = old with { Path = now, Name = name }; targets = new() { (now, old.IsDir) };
                    _main.AfterRename(old.Path, now);
                    Title = name + " - Properties"; _name.Text = name;
                }
                if (counting != null && !_cts.IsCancellationRequested) Count();
                if (now == null) return;
            }
            if (BoxesChanged)
            {
                bool? ro = _readOnly?.IsChecked != _wasReadOnly ? _readOnly?.IsChecked : null, hid = _hidden?.IsChecked != _wasHidden ? _hidden?.IsChecked : null;
                _status.Text = "Applying…";
                var (failed, error) = await Task.Run(() => { int n = SetAttributes(targets, ro, hid, out var e); return (n, e); });
                (_wasReadOnly, _wasHidden) = (_readOnly?.IsChecked, _hidden?.IsChecked);
                _main.ReloadAfterProperties();
                _status.Text = failed == 0 ? "" : $"Couldn't change {N(failed, "item")}: {error}"; _status.ToolTip = _status.Text;
                if (failed > 0) return;
            }
            if (close) Close();
        }
        finally { _busy = false; Changed(); }
    }

    private void Keys(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        // Enter on a button or link presses that; anywhere else (a tick box too) it is OK
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is not ITap) { e.Handled = true; _ = ApplyAsync(close: true); }
    }
}

/// How the file window opens Properties and takes back what the window did.
public partial class MainWindow
{
    private void ShowProperties()
    {
        var sel = Sel();
        if (sel.Count > 0) PropertiesWindow.Open(this, sel.Select(PropItem.From).ToList());
        else if (_tab.Current is { } dir && !IsPage(dir) && !IsSearch(dir)) PropertiesOf(IsUsage(dir) ? UsageDir(dir) : dir);
    }

    /// Properties of a folder or drive known only by its path.
    internal void PropertiesOf(string path) => PropertiesWindow.Open(this, new() { PropItem.Folder(path) });

    internal void Say(string text) => Flash(text);

    internal void ReloadAfterProperties() => ReloadActive();

    internal void ShowTarget(string target) { ShowInFolder(target); Activate(); }

    /// The list follows a rename made in Properties; if the open folder itself (or one above it) was renamed, the tab goes with it.
    internal void AfterRename(string old, string now)
    {
        if (_tab.Current is not { } cur) return;
        string tag = IsUsage(cur) ? UsageTag : "", dir = cur[tag.Length..];
        if (string.Equals(dir, old, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(old + "\\", StringComparison.OrdinalIgnoreCase)) Navigate(tag + now + dir[old.Length..], push: false);
        else if (IsVirtual(cur)) ReloadActive();   // search results, disk space, Home: read again, or the old name stays on the page
        else if (string.Equals(Path.GetDirectoryName(now), cur, StringComparison.OrdinalIgnoreCase)) { _tab.SelectAfterLoad = new HashSet<string>(new[] { now }, StringComparer.OrdinalIgnoreCase); LoadTab(_tab); }
    }
}
