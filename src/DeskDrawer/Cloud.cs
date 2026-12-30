using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskDrawer;

public enum CloudMark { None, Online, Local, Always, Syncing, Error, Warning }

/// OneDrive's state of an item, like File Explorer's Status column. Only attributes and the property Windows shows there are read: no file is ever
/// opened, so nothing is downloaded by looking.
public static class Cloud
{
    // Windows' attribute bits for files that live in the cloud
    private const int RecallOnOpen = 0x40000, Pinned = 0x80000, RecallOnData = 0x400000;

    private static string[]? _roots;
    /// The folders OneDrive syncs (personal, work and SharePoint libraries), each ending with a backslash.
    internal static string[] Roots
    {
        get => _roots ??= FindRoots();
        set => _roots = value;   // the self-test uses a folder of its own
    }

    private static string[] FindRoots()
    {
        var found = new List<string?> { Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveConsumer"), Environment.GetEnvironmentVariable("OneDriveCommercial") };
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers\OneDrive");
            foreach (var n in k?.GetSubKeyNames() ?? Array.Empty<string>()) { using var s = k!.OpenSubKey(n); found.Add(s?.GetValue("MountPoint") as string); }
        }
        catch { }
        return found.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.TrimEnd('\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool InRoot(string path)
    {
        foreach (var r in Roots) if (path.StartsWith(r, StringComparison.OrdinalIgnoreCase) || (path.Length == r.Length - 1 && r.StartsWith(path, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    /// The mark that the attributes alone give: no disk access, so rows have it from their first frame. A folder's attributes don't say whether
    /// everything inside is here, so an unpinned folder waits for Refine.
    internal static CloudMark From(string path, FileAttributes attrs, bool isDir)
    {
        if (!InRoot(path)) return CloudMark.None;
        int a = (int)attrs;
        if (path.EndsWith(@"\desktop.ini", StringComparison.OrdinalIgnoreCase)) return CloudMark.None;   // never synced
        if ((a & Pinned) != 0) return CloudMark.Always;
        if (isDir) return CloudMark.None;
        return (a & (RecallOnData | RecallOnOpen)) != 0 ? CloudMark.Online : CloudMark.Local;
    }

    /// Reading this file's content would make OneDrive download it.
    internal static bool IsOnlineOnly(string path) { try { return ((int)File.GetAttributes(path) & (RecallOnData | RecallOnOpen)) != 0; } catch { return false; } }

    /// System.StorageProviderState as Windows reports it, on top of the attribute mark.
    internal static CloudMark Mark(CloudMark fromAttributes, int state, bool isDir) => state switch
    {
        4 or 5 or 6 or 10 => CloudMark.Syncing,
        7 => CloudMark.Error,
        8 => CloudMark.Warning,
        9 => CloudMark.None,
        1 when isDir => CloudMark.Online,
        2 when isDir => CloudMark.Local,
        3 when isDir => CloudMark.Always,
        _ => fromAttributes,
    };

    // ---------- the states only Windows' property knows (folders, syncing, errors), read on one worker ----------

    private static readonly Stack<FileEntry> Waiting = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _worker;

    internal static bool Off;   // View > OneDrive marks is off: nothing is shown, so Windows isn't asked either

    public static void Refine(IReadOnlyList<FileEntry> entries)
    {
        if (Off) return;
        // taken from the top: what was asked about last comes first, and in it the folders (they have no mark without this)
        var mine = entries.Where(e => InRoot(e.FullPath)).OrderByDescending(e => e.IsDir).Reverse().ToList();
        if (mine.Count == 0) return;
        lock (Waiting)
        {
            if (Waiting.Count > 5000) Waiting.Clear();   // the folders before this one can wait for their next visit
            foreach (var e in mine) Waiting.Push(e);
        }
        if (_worker == null)
        {
            _worker = new Thread(Run) { IsBackground = true, Name = "DeskDrawer cloud marks", Priority = ThreadPriority.BelowNormal };
            _worker.SetApartmentState(ApartmentState.STA); _worker.Start();
        }
        Wake.Set();
    }

    private static void Run()
    {
        var batch = new List<(FileEntry E, CloudMark M)>();
        for (;;)
        {
            FileEntry? e; lock (Waiting) Waiting.TryPop(out e);
            if (e == null) { Post(batch); Forget(); Wake.WaitOne(); continue; }
            if (State(e.FullPath) is { } s) { var m = Mark(e.BaseCloud, s, e.IsDir); if (m != e.Cloud) batch.Add((e, m)); }
            if (batch.Count >= 40) Post(batch);
        }
    }

    private static void Post(List<(FileEntry E, CloudMark M)> batch)
    {
        if (batch.Count == 0) return;
        var now = batch.ToArray(); batch.Clear();
        Application.Current?.Dispatcher.BeginInvoke(() => { foreach (var (e, m) in now) e.Cloud = m; }, System.Windows.Threading.DispatcherPriority.Background);
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Id; public int Pid; }

    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        void BindToHandler(); void GetParent(); void GetDisplayName(); void GetAttributes(); void Compare();   // IShellItem, not used
        void GetPropertyStore(); void GetPropertyStoreWithCreateObject(); void GetPropertyStoreForKeys(); void GetPropertyDescriptionList(); void Update();
        void GetProperty(); void GetCLSID(); void GetFileTime(); void GetInt32(); void GetString();
        [PreserveSig] int GetUInt32(in PropertyKey key, out uint value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, in Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem2? item);

    private static readonly PropertyKey StorageProviderState = new() { Id = new Guid("E77E90DF-6271-4F5B-834F-2DD1F245DDA4"), Pid = 3 };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromRelativeName(IShellItem2 folder, string name, IntPtr pbc, in Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem2? item);

    // In a OneDrive folder, naming an item by its whole path costs about 60 ms; by its name inside an opened folder, about 3. So the folder is kept while its items are asked about.
    [ThreadStatic] private static IShellItem2? _folder;
    [ThreadStatic] private static string? _folderPath;

    private static void Forget() { if (_folder != null) Marshal.FinalReleaseComObject(_folder); _folder = null; _folderPath = null; }

    internal static int? State(string path)
    {
        try
        {
            if (Path.GetDirectoryName(path) is not { } dir) return null;
            if (dir != _folderPath)
            {
                Forget();
                if (SHCreateItemFromParsingName(dir, IntPtr.Zero, typeof(IShellItem2).GUID, out _folder) != 0 || _folder == null) return null;
                _folderPath = dir;
            }
            if (SHCreateItemFromRelativeName(_folder!, Path.GetFileName(path), IntPtr.Zero, typeof(IShellItem2).GUID, out var item) != 0 || item == null) return null;
            try { return item.GetUInt32(StorageProviderState, out var v) == 0 ? (int)v : null; }
            finally { Marshal.FinalReleaseComObject(item); }
        }
        catch { return null; }
    }
}

/// The small badge on a row's icon. An Image, so a press on it picks up the file like a press on the icon.
public sealed class CloudBadge : Image
{
    public static readonly DependencyProperty MarkProperty = DependencyProperty.Register(nameof(Mark), typeof(CloudMark), typeof(CloudBadge),
        new PropertyMetadata(CloudMark.None, (d, e) => ((CloudBadge)d).Show((CloudMark)e.NewValue)));
    public CloudMark Mark { get => (CloudMark)GetValue(MarkProperty); set => SetValue(MarkProperty, value); }

    public CloudBadge() { HorizontalAlignment = HorizontalAlignment.Left; VerticalAlignment = VerticalAlignment.Bottom; Visibility = Visibility.Collapsed; }

    /// Set on the window (View > OneDrive marks); every badge inside inherits it, in every view and both sides of a split.
    public static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached("Shown", typeof(bool), typeof(CloudBadge),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, (d, _) => { if (d is CloudBadge b) b.Show(b.Mark); }));

    private static readonly ImageSource?[] Pictures = new ImageSource?[7];

    private void Show(CloudMark m)
    {
        if (m == CloudMark.None || !(bool)GetValue(ShownProperty)) { Visibility = Visibility.Collapsed; Source = null; ToolTip = null; return; }
        Source = Pictures[(int)m] ??= Draw(m);
        ToolTip = m switch
        {
            CloudMark.Online => "OneDrive: online only", CloudMark.Local => "OneDrive: on this PC", CloudMark.Always => "OneDrive: always kept on this PC",
            CloudMark.Syncing => "OneDrive: waiting to sync", CloudMark.Error => "OneDrive: sync problem", _ => "OneDrive: needs attention",
        };
        Visibility = Visibility.Visible;
    }

    private static ImageSource Draw(CloudMark m)
    {
        static SolidColorBrush B(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
        var blue = B(0x0F, 0x78, 0xD4); var green = B(0x10, 0x89, 0x3E); var red = B(0xC4, 0x2B, 0x1C); var amber = B(0xF7, 0x9B, 0x0B); var white = Brushes.White;
        var (fill, edge, line, shape) = m switch
        {
            CloudMark.Online => ((Brush)white, (Brush)blue, (Brush)blue, "M5,11.5 C2.6,11.5 2.6,8 5,7.8 C5,4.6 10,4.2 10.6,7 C13.4,6.8 13.6,11.5 11,11.5 Z"),
            CloudMark.Local => (white, green, green, "M4.5,8.3 L7,10.8 L11.5,5.8"),
            CloudMark.Always => (green, green, white, "M4.5,8.3 L7,10.8 L11.5,5.8"),
            CloudMark.Syncing => (blue, blue, white, "M4.5,7 C5.5,3.8 10,3.8 11.3,6.3 M11.5,3.8 L11.4,6.4 L8.8,6.3 M11.5,9 C10.5,12.2 6,12.2 4.7,9.7 M4.5,12.2 L4.6,9.6 L7.2,9.7"),
            CloudMark.Error => (red, red, white, "M5.3,5.3 L10.7,10.7 M10.7,5.3 L5.3,10.7"),
            _ => (amber, amber, white, "M8,4.2 L8,9 M8,11.3 L8,11.8"),
        };
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(fill, new Pen(edge, 1.4), new EllipseGeometry(new Point(8, 8), 7.2, 7.2)));
        g.Children.Add(new GeometryDrawing(null, new Pen(line, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, Geometry.Parse(shape)));
        g.Freeze();
        var img = new DrawingImage(g); img.Freeze(); return img;
    }
}
