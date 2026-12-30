using System.IO;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// Libraries, the Recycle Bin and the Network. The bin check recycles, restores and deletes one throw-away file of its own: nothing else in the bin is touched.
    internal static void PlacesChecks(Action<string, bool, string> report)
    {
        void check(string n, bool ok, string x = "") => report(n, ok, x);
        var libs = Places.Libraries();
        check("libraries: Documents, Music, Pictures and Videos resolve to real folders", libs.Count > 0 && libs.All(l => Directory.Exists(l.Path)), string.Join(", ", libs.Select(l => l.Name)));
        check("up: a share goes to its computer, a computer to Network, Network to This PC, the bin nowhere",
            Places.Parent(@"\\PC\share") == @"net:\\PC" && Places.Parent(@"net:\\PC") == "net:" && Places.Parent("net:") == "shell:ThisPC" && Places.Parent("bin:") == null && Places.Parent(@"\\PC\share\sub") == null && Places.Parent(@"C:\x") == null);
        check("sidebar: typed names reach unpinned entries", MainWindow.SidebarAlias(" this pc ") == "shell:ThisPC" && MainWindow.SidebarAlias("Recycle Bin") == "bin:" && MainWindow.SidebarAlias("Network") == "net:" && MainWindow.SidebarAlias("libraries") == "shell:Libraries" && MainWindow.SidebarAlias(@"C:\x") == null);
        {   // the unpinned list survives a save and a read
            string f = Path.Combine(Path.GetTempPath(), "dd-sidebar-" + Guid.NewGuid().ToString("N")[..6] + ".json");
            try { var st = new Settings(); st.HiddenSidebar.AddRange(new[] { "bin:", "net:" }); File.WriteAllText(f, System.Text.Json.JsonSerializer.Serialize(st, SettingsJson.Default.Settings)); var back = Settings.ReadFrom(f, out _); check("sidebar: the unpinned entries are saved with the other settings", back.HiddenSidebar.SequenceEqual(new[] { "bin:", "net:" }), string.Join(",", back.HiddenSidebar)); }
            finally { try { File.Delete(f); File.Delete(f + ".bak"); } catch { } }
        }
        {   // the desktop icons: on points their "open" at DeskDrawer, off removes only ours (a test root, never the real classes)
            string root = @"Software\ddtest-" + Guid.NewGuid().ToString("N")[..6], exe = @"C:\x\DeskDrawer.exe", bin = "{645FF040-5081-101B-9F08-00AA002F954E}", pc = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
            var cu = Microsoft.Win32.Registry.CurrentUser;
            try
            {
                using (var k = cu.CreateSubKey($@"{root}\CLSID\{pc}\shell\open\command")) k.SetValue("", "other.exe");   // someone else's: must survive
                DefaultApp.Places(true, exe, root);
                string Cmd(string c) { using var k = cu.OpenSubKey($@"{root}\CLSID\{c}\shell\open\command"); return k?.GetValue("") as string ?? ""; }
                bool onOk = Cmd(bin) == "\"" + exe + "\" \"bin:\"";
                DefaultApp.Places(false, exe, root);
                check("desktop icons: Recycle Bin opens DeskDrawer's bin, and off removes only DeskDrawer's entries", onOk && Cmd(bin) == "" && Cmd(pc) == "other.exe", $"on {onOk}, bin after off '{Cmd(bin)}', foreign '{Cmd(pc)}'");
            }
            finally { cu.DeleteSubKeyTree(root, false); }
        }
        {   // apps that ask for "open" or "explore" by name (a test root again)
            string root = @"Software\ddtest-" + Guid.NewGuid().ToString("N")[..6], exe = @"C:\x\DeskDrawer.exe";
            var cu = Microsoft.Win32.Registry.CurrentUser;
            try
            {
                using (var k = cu.CreateSubKey($@"{root}\Drive\shell\open\command")) k.SetValue("", "other.exe");   // someone else's: must survive
                DefaultApp.Verbs(true, exe, root);
                string Cmd(string c) { using var k = cu.OpenSubKey($@"{root}\{c}\command"); return k?.GetValue("") as string ?? ""; }
                string want = "\"" + exe + "\" \"%1\"";
                bool onOk = Cmd(@"Directory\shell\open") == want && Cmd(@"Directory\shell\explore") == want && Cmd(@"Drive\shell\explore") == want && Cmd(@"Drive\shell\open") == "other.exe";
                DefaultApp.Verbs(false, exe, root);
                check("folder verbs: open and explore go to DeskDrawer, off removes only DeskDrawer's", onOk && Cmd(@"Directory\shell\open") == "" && Cmd(@"Directory\shell\explore") == "" && Cmd(@"Drive\shell\explore") == "" && Cmd(@"Drive\shell\open") == "other.exe", $"on {onOk}");
            }
            finally { cu.DeleteSubKeyTree(root, false); }
        }
        {   // explorer.exe started by an app: which command lines are a folder DeskDrawer takes over
            (string Line, string? Want)[] cases =
            {
                (@"""C:\WINDOWS\explorer.exe"" /select,""C:\a b\c""", @"C:\a b\c"), (@"C:\WINDOWS\explorer.exe /select,C:\x\f.txt", @"C:\x\f.txt"),
                (@"explorer.exe ""C:\a, b""", @"C:\a, b"), (@"explorer /e,/select,""C:/x/y""", @"C:\x\y"), (@"explorer.exe /e, C:", @"C:\"), (@"explorer.exe \\pc\share", @"\\pc\share"),
                (@"C:\WINDOWS\Explorer.EXE", null), (@"explorer.exe /factory,{75dff2b7-6936-4c06-a8bb-676a7b00b24b} -Embedding", null), (@"explorer.exe shell:Downloads", null),
                (@"explorer.exe ::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", null), (@"explorer.exe /root,C:\x", null), (@"explorer.exe https://example.com", null), ("explorer.exe .", null),
            };
            var wrong = cases.Where(c => ExplorerCatch.Target(c.Line) != c.Want).Select(c => $"{c.Line} -> {ExplorerCatch.Target(c.Line)}").ToList();
            check("explorer.exe command lines: folders and files are taken over, everything else stays File Explorer's", wrong.Count == 0, string.Join("; ", wrong));
        }
        {   // an antivirus got in the way: the signs, read from the self-test's own folder
            string note = System.IO.Path.Combine(Settings.Folder, "explorer-takeover.txt"), removed = System.IO.Path.Combine(Settings.Folder, "explorer-catch-off.txt");
            System.IO.Directory.CreateDirectory(Settings.Folder); System.IO.File.Delete(removed);
            System.IO.File.WriteAllText(note, "done"); bool quiet = ExplorerCatch.LastTimeReason() == null;
            System.IO.File.WriteAllText(note, "pending"); bool killed = ExplorerCatch.LastTimeReason() != null, once = ExplorerCatch.LastTimeReason() == null;
            System.IO.File.WriteAllText(note, "pending"); System.IO.File.SetLastWriteTimeUtc(note, DateTime.UtcNow.AddDays(-400)); bool oldBoot = ExplorerCatch.LastTimeReason() == null;
            System.IO.File.WriteAllText(removed, "removed"); bool gone = ExplorerCatch.LastTimeReason() != null && !System.IO.File.Exists(removed);
            System.IO.File.Delete(note);
            check("antivirus signs: killed just after a takeover or program removed say so once; a clean end or an old note do not", quiet && killed && once && oldBoot && gone, $"clean {quiet}, killed {killed}, once {once}, old {oldBoot}, removed {gone}");
        }
        {   // the Sidebar submenu: a toggle keeps the menu open, flips its tick at once, and a second click undoes the first
            bool keep = Settings.NoSave; Settings.NoSave = true; var hidden = Settings.Load().HiddenSidebar.ToList();
            var w = MainWindow.ForPick(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "", "Open", Array.Empty<string>(), -1, "Open", 0, 0, 800, 600);
            try
            {
                Settings.Load().HiddenSidebar.Clear();
                var cm = new System.Windows.Controls.ContextMenu(); w.AddSidebarItems(cm.Items, null);
                var sub = (System.Windows.Controls.MenuItem)cm.Items[0]; var libRow = (System.Windows.Controls.MenuItem)sub.Items[3]; var restore = (System.Windows.Controls.MenuItem)sub.Items[^1];
                string tick() => ((System.Windows.Controls.TextBlock)libRow.Icon).Text;
                string before = tick(); bool stays = libRow.StaysOpenOnClick;
                libRow.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent)); bool hid = Settings.Load().HiddenSidebar.Contains(Places.LibrariesTag); string off = tick(); bool canRestore = restore.IsEnabled;
                libRow.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent)); bool back = !Settings.Load().HiddenSidebar.Contains(Places.LibrariesTag);
                check("sidebar menu: a toggle stays open, changes its tick at once and a second click undoes it", stays && before.Length > 0 && hid && off == "" && canRestore && back && tick() == before && !restore.IsEnabled, $"stays {stays}, hid {hid}, back {back}");
                var oldOrder = Settings.Load().SidebarOrder.ToList(); Settings.Load().SidebarOrder.Clear();
                try
                {
                    string tags() => string.Join(",", w.TopTags()); string was = tags();
                    w.TopMove(Places.BinTag, "shell:Home", false);   // the Recycle Bin dragged above Home
                    string moved = tags(); bool saved = Settings.Load().SidebarOrder.Count > 0;
                    restore.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                    check("sidebar order: dragging an entry above another moves it, saves, and 'Restore default sidebar' puts it back", moved.StartsWith(Places.BinTag + ",") && saved && tags() == was && Settings.Load().SidebarOrder.Count == 0, moved + " | " + tags());
                }
                finally { Settings.Load().SidebarOrder.Clear(); Settings.Load().SidebarOrder.AddRange(oldOrder); }
            }
            finally { w.FinishPick(); Settings.Load().HiddenSidebar.Clear(); Settings.Load().HiddenSidebar.AddRange(hidden); Settings.NoSave = keep; }
        }
        {   // "Always use this app" keeps the type's icon and can be taken back (a test root, never the real classes)
            string root = @"Software\ddtest-" + Guid.NewGuid().ToString("N")[..6]; var cu = Microsoft.Win32.Registry.CurrentUser;
            string Val(string k) { using var key = cu.OpenSubKey($@"{root}\{k}"); return key?.GetValue("") as string ?? "(none)"; }
            try
            {
                using (var k = cu.CreateSubKey($@"{root}\.ddt")) k.SetValue("", "old.type");
                var undo = OpenWithApps.PointType(@"C:\x\app.exe", ".ddt", "old.ico", root);
                string now = Val(".ddt"), icon = Val(now + @"\DefaultIcon"); undo();
                var undoNew = OpenWithApps.PointType(@"C:\x\app.exe", ".ddn", null, root); string fallback = Val(@"DeskDrawer.Open.app.ddn\DefaultIcon"); undoNew();
                check("always use: the type keeps its icon and undo puts the old app back", now == "DeskDrawer.Open.app.ddt" && icon == "old.ico" && Val(".ddt") == "old.type" && fallback == "\"C:\\x\\app.exe\",0" && cu.OpenSubKey($@"{root}\.ddn") == null, $"{now} {icon} {Val(".ddt")} {fallback}");
            }
            finally { cu.DeleteSubKeyTree(root, false); }
        }
        {   // unpinning the last pin takes it out of the sidebar; an empty read on its own leaves the sidebar alone
            var w = MainWindow.ForPick(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "", "Open", Array.Empty<string>(), -1, "Open", 0, 0, 800, 600);
            try
            {
                w.ShowPins(new() { ("only", @"C:\Windows") }); w.ShowPins(new()); int kept = w.PinTags().Count;
                w.ShowPins(new(), @"c:\windows"); check("unpinning the last pin removes it from the sidebar", kept == 1 && w.PinTags().Count == 0, $"kept {kept}, after {w.PinTags().Count}");
            }
            finally { w.FinishPick(); }
        }
        {   // reordering the pinned folders
            var cur = new List<string> { "A", "B", "C", "D" };
            bool mv = string.Join("", MainWindow.Moved(cur, "D", "B", false)) == "ADBC" && string.Join("", MainWindow.Moved(cur, "A", "C", true)) == "BCAD" && string.Join("", MainWindow.Moved(cur, "B", "B", true)) == "ABCD" && string.Join("", MainWindow.Moved(cur, "a", "d", true)) == "BCDA" && string.Join("", MainWindow.Moved(cur, "X", "B", true)) == "ABCD";
            check("pinned folders: dragging one before or after another gives the right order (itself and unknown ones change nothing)", mv, "");
            var pins = new List<(string Name, string Path)> { ("a", "A"), ("b", "B"), ("n", "NEW"), ("c", "C") };
            var cur2 = new List<string> { "home", "recent", "quick", "pc", "net", "bin" };
            check("sidebar order: moved entries take their own slots, the rest stay put",
                string.Join(",", MainWindow.SlotOrder(cur2, new List<string> { "bin", "home" })) == "bin,recent,quick,pc,net,home" && string.Join(",", MainWindow.SlotOrder(cur2, new())) == string.Join(",", cur2)
                && string.Join(",", MainWindow.SlotOrder(cur2, new List<string> { "PC", "gone", "Home" })) == "pc,recent,quick,home,net,bin", "");
            check("pinned folders: your order first, a new pin after it", string.Join("", Pinned.Sorted(pins, new List<string> { "C", "A", "gone", "B" }).Select(p => p.Path)) == "CABNEW" && string.Join("", Pinned.Sorted(pins, new()).Select(p => p.Path)) == "ABNEWC", "");
        }
        string dir = Path.Combine(Path.GetTempPath(), "dd-bin-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(dir);
        // .url: Windows never shows that extension, so every PC checks that the list still has the real name
        string name = "bintest-" + Guid.NewGuid().ToString("N")[..8] + ".url", file = Path.Combine(dir, name);
        try
        {
            ShellOps.Silent = true; File.WriteAllText(file, "recycle me");
            bool del = ShellOps.Delete(new[] { file }, IntPtr.Zero);
            var sw = System.Diagnostics.Stopwatch.StartNew(); var rows = Places.BinItems(); var ms = sw.ElapsedMilliseconds;
            var row = rows.FirstOrDefault(r => r.Name == name);
            check("recycle bin: a deleted file is listed with where it came from and when", del && row != null && string.Equals(row.From.TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase) && Math.Abs((DateTime.Now - row.Deleted).TotalMinutes) < 5 && row.Size == 10, $"{rows.Count} items in {ms} ms; names {string.Join("/", rows.Take(4).Select(r => r.Name + "@" + r.From + "#" + r.Size))}; from '{row?.From}' size {row?.Size} at {row?.Deleted}");
            if (row == null) return;
            int back = Places.Restore(new[] { row.Key });
            check("recycle bin: Restore puts it back where it was, and it leaves the bin", back == 1 && File.Exists(file) && File.ReadAllText(file) == "recycle me" && !Places.BinItems().Any(r => r.Key == row.Key), $"restored {back}, back on disk {File.Exists(file)}");
            ShellOps.Delete(new[] { file }, IntPtr.Zero);
            var row2 = Places.BinItems().FirstOrDefault(r => r.Name == name);
            bool gone = row2 != null && ShellOps.Delete(new[] { row2.Key }, IntPtr.Zero, permanent: true) && !Places.BinItems().Any(r => r.Name == name);
            check("recycle bin: Delete forever removes it for good", gone && !File.Exists(file), ShellOps.LastError ?? "");
        }
        catch (Exception ex) { check("recycle bin: no exception", false, ex.ToString()); }
        finally
        {
            ShellOps.Silent = false;
            try { foreach (var r in Places.BinItems().Where(r => r.Name == name || r.Name.StartsWith("bintest-"))) ShellOps.Delete(new[] { r.Key }, IntPtr.Zero, permanent: true); } catch { }   // never leave the test file in the user's bin
            try { Directory.Delete(dir, true); } catch { }
        }
        if (Environment.GetEnvironmentVariable("DD_NETTEST") != "1") return;   // Windows itself takes about 30 s to look at the network: opt-in
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew(); var pcs = Places.Network(Places.NetTag); long t = sw.ElapsedMilliseconds;
            check("network: the computers list reads without an error (it may be empty when network discovery is off)", pcs.All(p => p.Path.StartsWith(@"net:\\")), $"{pcs.Count} found in {t} ms: {string.Join(", ", pcs.Select(p => p.Name).Take(8))}");
            if (pcs.Count > 0) { var shares = Places.Network(pcs[0].Path); check("network: a computer's shares are real \\\\name\\share paths", shares.All(s => s.Path.StartsWith(@"\\")), $"{pcs[0].Name}: {shares.Count} shares"); }
        }
        catch (Exception ex) { check("network: no exception", false, ex.ToString()); }
    }
}
