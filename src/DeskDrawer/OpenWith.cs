using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DeskDrawer;

/// The apps that can open a file type, read from Windows' own handler list (SHAssocEnumHandlers: the registry's OpenWithList / OpenWithProgids / App Paths and Store apps,
/// exactly what Windows' own "How do you want to open this?" lists), and the means to run one. Everything COM runs on the shell thread that built it.
public sealed class OpenChoice
{
    public string Name = "", Ui = ""; public bool Recommended; public ImageSource? Icon;
    internal OpenWithApps.IAssocHandler? H;
}

public static class OpenWithApps
{
    [ComImport, Guid("F04061AC-1659-4a3f-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAssocHandler
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);
        [PreserveSig] int IsRecommended();
        [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
        [PreserveSig] int Invoke(IntPtr dataObject);
        [PreserveSig] int CreateInvoker(IntPtr dataObject, out IAssocHandlerInvoker invoker);
    }
    [ComImport, Guid("92218CAB-ECAA-4335-8133-807FD234C2EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAssocHandlerInvoker { [PreserveSig] int SupportsSelection(); [PreserveSig] int Invoke(); }
    [ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEnumAssocHandlers { [PreserveSig] int Next(uint count, out IAssocHandler handler, out uint fetched); }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem { [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHAssocEnumHandlers(string ext, int filter, out IEnumAssocHandlers list);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, IntPtr bc, ref Guid riid, out IShellItem item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint n);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr a, IntPtr b);

    /// The apps for this extension (".txt"), recommended ones first, then the rest by name. Runs on the shell thread; a type with no extension has none.
    public static Task<List<OpenChoice>> EnumerateAsync(string ext)
    {
        ext = ext.ToLowerInvariant();
        lock (Cache)
        {
            if (Cache.TryGetValue(ext, out var hit) && Environment.TickCount64 - hit.At < 120_000 && !hit.Task.IsFaulted) return hit.Task;
            var tcs = new TaskCompletionSource<List<OpenChoice>>();
            ShellMenu.Sta().BeginInvoke(() => { try { tcs.SetResult(Enumerate(ext)); } catch (Exception ex) { tcs.SetException(ex); } });
            Cache[ext] = (tcs.Task, Environment.TickCount64); return tcs.Task;
        }
    }
    // Windows takes 100-250 ms to list the apps, so the list is asked for as soon as the file's menu opens and kept for two minutes: by the click it is there.
    private static readonly Dictionary<string, (Task<List<OpenChoice>> Task, long At)> Cache = new();
    public static void Warm(string path) { _ = IndexAsync(); if (Path.GetExtension(path).Length > 1) _ = EnumerateAsync(Path.GetExtension(path)); }

    internal static List<OpenChoice> Enumerate(string ext)
    {
        var list = new List<OpenChoice>();
        if (ext.Length < 2 || SHAssocEnumHandlers(ext, 0, out var en) != 0 || en == null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sw = Stopwatch.StartNew(); long tNext = 0, tIcon = 0, tName = 0;
        while (true)
        {
            long t0 = sw.ElapsedMilliseconds; bool more = en.Next(1, out var h, out uint got) == 0 && got == 1; tNext += sw.ElapsedMilliseconds - t0; if (!more) break;
            try
            {
                long t1 = sw.ElapsedMilliseconds; h.GetUIName(out var ui); h.GetName(out var name); h.GetIconLocation(out var ip, out int ix); tName += sw.ElapsedMilliseconds - t1;
                if (string.IsNullOrWhiteSpace(ui) || !seen.Add(ui)) { Marshal.ReleaseComObject(h); continue; }
                list.Add(new OpenChoice { Name = name ?? "", Ui = ui, Recommended = h.IsRecommended() == 0, Icon = Timed(() => IconFrom(ip, ix) ?? IconFrom(name, 0), ref tIcon), H = h });
            }
            catch { }
        }
        Trace = $"next {tNext} ms, names {tName} ms, icons {tIcon} ms";
        return list.OrderByDescending(c => c.Recommended).ThenBy(c => c.Ui, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static string Trace = "";
    private static T Timed<T>(Func<T> f, ref long total) { long t = Environment.TickCount64; var r = f(); total += Environment.TickCount64 - t; return r; }
    private static ImageSource? IconFrom(string? loc, int index)
    {
        try
        {
            if (string.IsNullOrEmpty(loc)) return null;
            loc = Environment.ExpandEnvironmentVariables(loc.Trim('"'));
            if (!File.Exists(loc)) return null;
            if (loc.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || loc.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))   // Store apps give a picture, not an icon
            {
                var bi = new BitmapImage(); bi.BeginInit(); bi.UriSource = new Uri(loc); bi.DecodePixelWidth = 64; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit(); bi.Freeze(); return bi;
            }
            var big = new IntPtr[1]; if (ExtractIconEx(loc, index, big, null, 1) == 0 || big[0] == IntPtr.Zero) return null;
            try { var bs = Imaging.CreateBitmapSourceFromHIcon(big[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); bs.Freeze(); return bs; } finally { DestroyIcon(big[0]); }
        }
        catch { return null; }
    }

    /// Windows keeps a protected "UserChoice" for a type the user (or Windows) has already picked an app for; only Windows Settings may change that.
    public static bool HasUserChoice(string ext) =>
        Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}\UserChoice")?.GetValue("ProgId") != null;

    /// Opens the file with the app (on the shell thread). With always: Windows' own MakeDefault, the call its dialog uses. Returns a sentence to show, or null when all went well.
    public static Task<string?> RunAsync(OpenChoice c, string path, bool always, bool run = true)
    {
        var tcs = new TaskCompletionSource<string?>();
        ShellMenu.Sta().BeginInvoke(() =>
        {
            string? note = null; IntPtr data = IntPtr.Zero;
            try
            {
                if (always && c.H!.MakeDefault(c.Ui) != 0) note = "Windows wouldn't set " + c.Ui + " as the default. Pick it in Settings > Default apps";
                if (!run) { tcs.SetResult(note); return; }
                var iidItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"); var bhid = new Guid("B8C0BD9F-ED24-455c-83E6-D5390C4FE8C4"); var iidData = new Guid("0000010E-0000-0000-C000-000000000046");
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iidItem, out var item) != 0 || item.BindToHandler(IntPtr.Zero, ref bhid, ref iidData, out data) != 0) throw new InvalidOperationException("Can't read " + Path.GetFileName(path));
                int hr = c.H!.CreateInvoker(data, out var inv) == 0 ? inv.Invoke() : c.H.Invoke(data);
                if (hr != 0) throw new InvalidOperationException(c.Ui + " wouldn't open it");
                tcs.SetResult(note);
            }
            catch (Exception ex) { tcs.SetResult(ex.Message); }
            finally { if (data != IntPtr.Zero) Marshal.Release(data); }
        });
        return tcs.Task;
    }

    /// Opens the file with an app picked from disk. With always, and no protected choice in the way, the type is pointed at it for this user only
    /// (HKCU, which Windows honours when there is no UserChoice); otherwise Settings > Default apps opens, since Windows lets nobody else change that.
    public static string? RunExe(string exe, string path, bool always, out Action? undo, bool run = true)
    {
        undo = null;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) ?? "" }; psi.ArgumentList.Add(path); if (run) Process.Start(psi)?.Dispose();
            if (!always) return null;
            string ext = Path.GetExtension(path);
            if (HasUserChoice(ext)) { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); return "Windows keeps your current choice for " + ext + ". Pick the app in Settings"; }
            undo = PointType(exe, ext, TypeDefaultIcon(ext));
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
            return $"{ext} files now open with {Path.GetFileNameWithoutExtension(exe)}. Ctrl+Z puts it back";
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// The icon the type's files have now, or null.
    private static string? TypeDefaultIcon(string ext) =>
        Registry.ClassesRoot.OpenSubKey(ext)?.GetValue("") is string now && now.Length > 0 ? Registry.ClassesRoot.OpenSubKey(now + @"\DefaultIcon")?.GetValue("") as string : null;

    /// Points the type at the app for this user and returns how to take it back. The new entry keeps the type's icon (without one the files went blank).
    internal static Action PointType(string exe, string ext, string? icon, string classes = @"Software\Classes")
    {
        var cu = Registry.CurrentUser; string id = "DeskDrawer.Open." + Path.GetFileNameWithoutExtension(exe) + ext;   // per type: each keeps its own icon
        using (var k = cu.CreateSubKey($@"{classes}\{id}\shell\open\command")) k.SetValue("", $"\"{exe}\" \"%1\"");
        using (var k = cu.CreateSubKey($@"{classes}\{id}\DefaultIcon")) k.SetValue("", string.IsNullOrEmpty(icon) ? $"\"{exe}\",0" : icon);
        string? before; bool had;
        using (var k = cu.OpenSubKey($@"{classes}\{ext}")) { had = k != null; before = k?.GetValue("") as string; }
        using (var k = cu.CreateSubKey($@"{classes}\{ext}")) k.SetValue("", id);
        return () =>
        {
            using (var k = cu.OpenSubKey($@"{classes}\{ext}", true))
            {
                if (k?.GetValue("") as string != id) return;   // changed again since: not ours to undo
                if (before == null) k.DeleteValue("", false); else k.SetValue("", before);
            }
            if (!had) try { cu.DeleteSubKey($@"{classes}\{ext}", false); } catch (InvalidOperationException) { }   // it has subkeys by now: leave it
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        };
    }

    // ---------- every installed app, for the search box ----------

    /// An installed program found outside the type's own list: a Start menu shortcut or an App Paths entry.
    public sealed class AppEntry { public string Name = "", Exe = ""; }
    private static Task<List<AppEntry>>? _index; private static long _indexAt;

    /// All installed programs, built once in the background (asked for as soon as a file's menu opens) and read at start and kept for an hour.
    // shortcut: Store apps that are not registered for the type are not here (a file can't be handed to them without their own activation call); add via shell:AppsFolder if wanted.
    public static Task<List<AppEntry>> IndexAsync()
    {
        lock (Cache)
        {
            if (_index != null && Environment.TickCount64 - _indexAt < 3_600_000 && !_index.IsFaulted) return _index;
            var tcs = new TaskCompletionSource<List<AppEntry>>(); _indexAt = Environment.TickCount64; _index = tcs.Task;
            var t = new Thread(() => { try { tcs.SetResult(BuildIndex()); } catch (Exception ex) { tcs.SetException(ex); } }) { IsBackground = true, Name = "app index" };
            t.SetApartmentState(ApartmentState.STA); t.Priority = ThreadPriority.BelowNormal; t.Start(); return _index;
        }
    }

    private static readonly string[] Junk = { "uninstall", "readme", "help", "manual", "documentation", "release notes", "license", "website", "web site" };

    internal static List<AppEntry> BuildIndex()
    {
        var byExe = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (Junk.Any(j => name.Contains(j, StringComparison.OrdinalIgnoreCase))) continue;
                    try { string t = sh.CreateShortcut(lnk).TargetPath; if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(t) && !byExe.ContainsKey(t)) byExe[t] = new AppEntry { Name = name, Exe = t }; } catch { }
                }
            }
        }
        catch { }
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var k = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths"); if (k == null) continue;
            foreach (var n in k.GetSubKeyNames())
            {
                try
                {
                    using var sk = k.OpenSubKey(n); string? exe = Environment.ExpandEnvironmentVariables((sk?.GetValue("") as string ?? "").Trim('"'));
                    if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe) && !byExe.ContainsKey(exe) && !n.Equals("DeskDrawer.exe", StringComparison.OrdinalIgnoreCase)) byExe[exe] = new AppEntry { Name = Path.GetFileNameWithoutExtension(n), Exe = exe };
                }
                catch { }
            }
        }
        return byExe.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// The items whose name holds every word typed, best first: name starts with it, then a word starts with it, then anywhere. Empty query: nothing.
    public static List<T> Rank<T>(IEnumerable<T> items, Func<T, string> name, string query, int max = 30)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (words.Length == 0) return new();
        int Score(string n)
        {
            int total = 0;
            foreach (var w in words)
            {
                int at = n.IndexOf(w, StringComparison.CurrentCultureIgnoreCase); if (at < 0) return -1;
                total += at == 0 ? 0 : n.IndexOf(" " + w, StringComparison.CurrentCultureIgnoreCase) >= 0 ? 1 : 2;
            }
            return total;
        }
        return items.Select(i => (i, s: Score(name(i)))).Where(x => x.s >= 0).OrderBy(x => x.s).ThenBy(x => name(x.i), StringComparer.CurrentCultureIgnoreCase).Take(max).Select(x => x.i).ToList();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SHFI { public IntPtr hIcon; public int iIcon; public uint attr; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFI fi, uint cb, uint flags);
    private static readonly Dictionary<string, ImageSource?> ExeIcons = new(StringComparer.OrdinalIgnoreCase);
    internal static ImageSource? ExeIcon(string exe) { lock (ExeIcons) { if (!ExeIcons.TryGetValue(exe, out var i)) ExeIcons[exe] = i = IconFrom(exe, 0); return i; } }

    /// The picture Windows gives files of this type (32 px), from the name alone: the disk is not touched.
    internal static ImageSource? TypeIcon(string path)
    {
        var fi = new SHFI(); if (SHGetFileInfo(Path.GetFileName(path), 0x80, ref fi, (uint)Marshal.SizeOf<SHFI>(), 0x100 | 0x10) == IntPtr.Zero || fi.hIcon == IntPtr.Zero) return null;
        try { var bs = Imaging.CreateBitmapSourceFromHIcon(fi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); bs.Freeze(); return bs; } finally { DestroyIcon(fi.hIcon); }
    }

    /// Does the file's type have any registered type (ProgID) at all? Without one, handing it to Windows would show Windows' own "How do you want to open this file?", so DeskDrawer shows its window first.
    public static bool HasApp(string path)
    {
        string ext = Path.GetExtension(path); if (ext.Length < 2) return false;
        var sb = new System.Text.StringBuilder(260); uint n = 260;
        return AssocQueryString(0x400 /* ASSOCF_INIT_IGNOREUNKNOWN */, 20 /* ASSOCSTR_PROGID */, ext, null, sb, ref n) == 0;
    }
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int AssocQueryString(uint flags, int str, string assoc, string? extra, System.Text.StringBuilder output, ref uint len);
}

/// DeskDrawer's own "Open with": the file, a search box for any installed app, the apps that can open this type, "Always use this app", and a way to look for another app.
/// Opens only once the list is ready, so nothing appears half-built. Typing searches at once; Up/Down choose, Enter opens, Esc closes.
public sealed class OpenWithWindow : Window
{
    private sealed class Item { public string Text = ""; public ImageSource? Icon; public OpenChoice? Choice; public string? Exe; public bool Browse; }

    private readonly string _path, _ext; private readonly Action<string> _say; private readonly List<OpenChoice> _choices;
    private readonly List<Item> _items = new(); private readonly List<(Border Row, Border Bar)> _rows = new();
    private readonly CheckBox _always; private readonly TextBox _search; private readonly StackPanel _list = new(); private readonly ScrollViewer _scroll;
    private List<OpenWithApps.AppEntry> _index = new(); private int _sel = -1;
    internal int RowCount => _rows.Count;
    internal void SetQuery(string q) => _search.Text = q;
    internal void SetIndex(List<OpenWithApps.AppEntry> ix) { _index = ix; Render(); }

    /// Lists the apps and opens the window; the file is started when one is chosen. say shows a short message in the file window's status line.
    public static async void Pick(Window owner, string path, Action<string> say)
    {
        try
        {
            var load = OpenWithApps.EnumerateAsync(Path.GetExtension(path));
            if (await Task.WhenAny(load, Task.Delay(300)) != load) say("Looking for apps…");
            new OpenWithWindow(path, await load, say) { Owner = owner }.ShowDialog();
        }
        catch (Exception ex) { say(ex.Message); }
    }

    private readonly bool _setOnly; private readonly Action? _done;

    /// setOnly: choose the type's default app without opening the file (Properties > Change).
    internal OpenWithWindow(string path, List<OpenChoice> choices, Action<string> say, bool setOnly = false, Action? done = null)
    {
        _setOnly = setOnly; _done = done;
        _path = path; _ext = Path.GetExtension(path).ToLowerInvariant(); _choices = choices; _say = say;
        Title = "Open with"; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner; SetResourceReference(BackgroundProperty, "MenuBg");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        SourceInitialized += (_, _) => { int dark = Theme.IsLight ? 0 : 1; Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); };

        var root = new DockPanel { Margin = new Thickness(22, 20, 22, 18) };

        var head = new Grid { Margin = new Thickness(0, 0, 0, 16) }; DockPanel.SetDock(head, Dock.Top);
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) }); head.ColumnDefinitions.Add(new ColumnDefinition());
        var tile = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255)), Child = new Image { Source = OpenWithApps.TypeIcon(path), Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        head.Children.Add(tile);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(titles, 1);
        titles.Children.Add(Label(setOnly ? "DEFAULT APP FOR" : "OPEN WITH", 11, "FgDim", FontWeights.SemiBold));
        titles.Children.Add(Label(setOnly ? _ext + " files" : Path.GetFileName(path), 17, "Fg", FontWeights.SemiBold, new Thickness(0, 1, 0, 0)));
        head.Children.Add(titles); root.Children.Add(head);

        _search = new TextBox { Style = (Style)FindResource("Field"), Height = 34, Margin = new Thickness(0), Padding = new Thickness(38, 0, 12, 0), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };
        var hint = Label("Search all apps", 14, "FgFaint"); hint.IsHitTestVisible = false; hint.Margin = new Thickness(40, 0, 0, 0); hint.VerticalAlignment = VerticalAlignment.Center;
        var glass = new TextBlock { Text = "\uE721", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false }; glass.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
        var box = new Grid { Height = 34, Margin = new Thickness(0, 0, 0, 12) }; box.Children.Add(_search); box.Children.Add(hint); box.Children.Add(glass); DockPanel.SetDock(box, Dock.Top); root.Children.Add(box);
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Render(); };

        var foot = new Grid { Margin = new Thickness(0, 14, 0, 0) }; DockPanel.SetDock(foot, Dock.Bottom);
        _always = new CheckBox { Content = _ext.Length > 1 ? $"Always use this app for {_ext} files" : "Always use this app", VerticalAlignment = VerticalAlignment.Center, IsEnabled = _ext.Length > 1 };
        _always.SetResourceReference(ForegroundProperty, "Fg"); foot.Children.Add(_always);
        if (setOnly) { Title = "Change default app"; _always.IsChecked = true; _always.Visibility = Visibility.Collapsed; }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Button("Cancel", false, Close)); buttons.Children.Add(Button(setOnly ? "OK" : "Open", true, Go));
        foot.Children.Add(buttons); root.Children.Add(foot);

        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 330, Content = _list, Margin = new Thickness(-6, 0, -6, 0), Padding = new Thickness(6, 0, 6, 0) };
        root.Children.Add(_scroll); Content = root;

        Render();
        OpenWithApps.IndexAsync().ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.BeginInvoke(() => { _index = t.Result; if (_search.Text.Length > 0) Render(); }); });
        Loaded += (_, _) => _search.Focus(); PreviewKeyDown += Keys;
    }

    private TextBlock Label(string text, double size, string brush, FontWeight? w = null, Thickness? margin = null)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = w ?? FontWeights.Normal, Margin = margin ?? new Thickness(0), TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush); return t;
    }
    private TextBlock Section(string text) => Label(text.ToUpperInvariant(), 11, "FgDim", FontWeights.SemiBold, new Thickness(8, 10, 0, 6));

    /// Redraws the list for what is typed: nothing typed = this type's apps (recommended first); typing = every matching app, this type's own first.
    private void Render()
    {
        _list.Children.Clear(); _items.Clear(); _rows.Clear(); string q = _search.Text.Trim();
        if (q.Length == 0)
        {
            bool others = false;
            for (int i = 0; i < _choices.Count; i++)
            {
                if (i == 0 && _choices[0].Recommended) _list.Children.Add(Section("Recommended"));
                if (!_choices[i].Recommended && !others) { others = true; _list.Children.Add(Section(i == 0 ? "Apps" : "Other apps")); }
                AddRow(new Item { Text = _choices[i].Ui, Icon = _choices[i].Icon, Choice = _choices[i] });
            }
        }
        else
        {
            var own = OpenWithApps.Rank(_choices, c => c.Ui, q);
            var ownExes = _choices.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase); var ownNames = own.Select(c => c.Ui).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var more = OpenWithApps.Rank(_index.Where(a => !ownExes.Contains(a.Exe) && !_choices.Any(c => string.Equals(c.Ui, a.Name, StringComparison.OrdinalIgnoreCase))), a => a.Name, q, 30 - own.Count);
            if (own.Count + more.Count == 0) _list.Children.Add(Label($"No app called “{q}”", 13.5, "FgDim", margin: new Thickness(8, 14, 0, 6)));
            else _list.Children.Add(Section("Apps"));
            foreach (var c in own) AddRow(new Item { Text = c.Ui, Icon = c.Icon, Choice = c });
            foreach (var a in more) AddRow(new Item { Text = a.Name, Icon = OpenWithApps.ExeIcon(a.Exe), Exe = a.Exe });
        }
        _list.Children.Add(new Border { Height = 1, Margin = new Thickness(8, 10, 8, 6), Background = new SolidColorBrush(Color.FromArgb(0x24, 255, 255, 255)) });
        AddRow(new Item { Text = "Look for another app on this PC…", Browse = true });
        Select(0); _scroll.ScrollToTop();
    }

    private void AddRow(Item it)
    {
        var g = new Grid { Margin = new Thickness(6, 0, 8, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        if (it.Icon != null) g.Children.Add(new Image { Source = it.Icon, Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        else { var t = new TextBlock { Text = it.Browse ? "\uE8B7" : "\uECAA", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 19, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; t.SetResourceReference(TextBlock.ForegroundProperty, "FgDim"); g.Children.Add(t); }
        var label = Label(it.Text, 14, "Fg"); label.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(label, 1); g.Children.Add(label);
        var bar = new Border { Width = 3, Height = 20, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden }; bar.SetResourceReference(Border.BackgroundProperty, "Accent");
        var cell = new Grid(); cell.Children.Add(g); cell.Children.Add(bar);
        var b = new Border { Height = 46, CornerRadius = new CornerRadius(10), Child = cell, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        int at = _rows.Count; _rows.Add((b, bar)); _items.Add(it); _list.Children.Add(b);
        b.MouseEnter += (_, _) => { if (at != _sel) b.Background = new SolidColorBrush(Color.FromArgb(0x12, 255, 255, 255)); };
        b.MouseLeave += (_, _) => { if (at != _sel) b.Background = Brushes.Transparent; };
        b.MouseLeftButtonDown += (_, e) => { Select(at); _search.Focus(); if (e.ClickCount >= 2) Go(); };
    }

    private Border Button(string text, bool primary, Action click)
    {
        var t = Label(text, 13.5, primary ? "OnAccent" : "Fg", primary ? FontWeights.SemiBold : FontWeights.Normal); t.HorizontalAlignment = HorizontalAlignment.Center;
        var b = new Border { MinWidth = 88, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(10), Margin = new Thickness(8, 0, 0, 0), Child = t, Cursor = Cursors.Hand, Background = primary ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255)) };
        if (primary) b.SetResourceReference(Border.BackgroundProperty, "Accent");
        b.MouseLeftButtonUp += (_, _) => click(); return b;
    }

    private void Select(int i)
    {
        if (_sel >= 0 && _sel < _rows.Count) { _rows[_sel].Row.Background = Brushes.Transparent; _rows[_sel].Bar.Visibility = Visibility.Hidden; }
        _sel = _rows.Count == 0 ? -1 : Math.Clamp(i, 0, _rows.Count - 1); if (_sel < 0) return;
        _rows[_sel].Row.Background = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)); _rows[_sel].Bar.Visibility = Visibility.Visible; _rows[_sel].Row.BringIntoView();
    }

    private void Keys(object s, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: Select(_sel + 1); break;
            case Key.Up: Select(_sel - 1); break;
            case Key.PageDown: Select(_sel + 6); break;
            case Key.PageUp: Select(_sel - 6); break;
            case Key.Enter: Go(); break;
            case Key.Escape: if (_search.Text.Length > 0) _search.Clear(); else Close(); break;   // Esc clears the search first
            default: return;
        }
        e.Handled = true;
    }

    /// Opens the chosen app's way at once and closes: the app starts while the window goes, nothing waits on it.
    private async void Go()
    {
        if (_sel < 0) return;
        bool always = _always.IsChecked == true; var it = _items[_sel]; Action<string> say = _say; string path = _path;
        if (it.Choice != null) { Close(); if (await OpenWithApps.RunAsync(it.Choice, path, always, !_setOnly) is { } note) say(note); _done?.Invoke(); return; }
        if (it.Exe != null) { Close(); Start(it.Exe); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose an app to open " + Path.GetFileName(path), Filter = "Apps (*.exe)|*.exe", CheckFileExists = true };
        if (dlg.ShowDialog(this) != true) return;
        Close(); Start(dlg.FileName);

        void Start(string exe)
        {
            var note = OpenWithApps.RunExe(exe, path, always, out var undo, !_setOnly);
            if (undo != null && (Owner as MainWindow ?? Owner?.Owner as MainWindow) is { } m) m.PushUndo("default app for " + _ext + " files", _ => { undo(); return true; });
            if (note != null) say(note);
            _done?.Invoke();
        }
    }
}
