using System.IO;
using System.Text;

namespace DeskDrawer;

/// DeskDrawer.exe --selftest report.txt : exercises the file operations and the shell menu on a throw-away folder, no windows, then exits.
public static partial class SelfTest
{
    public static int Run(string reportFile)
    {
        var sb = new StringBuilder(); int fail = 0;
        void Check(string name, bool ok, string extra = "") { sb.AppendLine((ok ? "PASS " : "FAIL ") + name + (extra.Length > 0 ? "  " + extra : "")); if (!ok) fail++; }
        ShellOps.OwnClipboard = true;   // never the real clipboard (ShellOps.cs)
        {   // nor your settings (a switch turned off or a maximised window made checks fail): the defaults, in a file of its own
            string own = Path.Combine(Path.GetTempPath(), "dd-selftest-settings-" + Environment.ProcessId); Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, "settings.json"), "{\"ShortcutsMade\":true}"); Settings.UseOwnFile(Path.Combine(own, "settings.json"));
        }
        if (Environment.GetEnvironmentVariable("DD_SHARED_ONLY") != null) { SharedSettingsTest(Check); File.WriteAllText(reportFile, sb.ToString() + $"{fail} failure(s)"); return fail; }
        if (Environment.GetEnvironmentVariable("DD_CHECK87_ONLY") != null) { Check87Test(Check); File.WriteAllText(reportFile, sb.ToString() + $"{fail} failure(s)"); return fail; }
        if (Environment.GetEnvironmentVariable("DD_ODF_ONLY") != null) { OdfTest(Check); File.WriteAllText(reportFile, sb.ToString() + $"{fail} failure(s)"); return fail; }
        if (Environment.GetEnvironmentVariable("DD_SEARCHDISK_ONLY") != null) { SearchDiskTest(Check); File.WriteAllText(reportFile, sb.ToString() + $"{fail} failure(s)"); return fail; }
        {   // the update check: reading the checksum list, and (only when a test points DESK_UPDATE_BASE at a local release folder) the whole check and a verified download that is not run
            string sums = new string('a', 64) + " *" + Updater.Asset + "\r\n" + new string('b', 64) + " *Other-Setup.exe\n";
            {   // a shortcut to a folder opens inside DeskDrawer (handed to Windows, it opened in File Explorer)
                string dir = Path.Combine(Path.GetTempPath(), "dd-lnk-" + Guid.NewGuid().ToString("N")[..6]), target = Path.Combine(dir, "target"), lnk = Path.Combine(dir, "to target.lnk");
                Directory.CreateDirectory(target);
                try { dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!; dynamic l = sh.CreateShortcut(lnk); l.TargetPath = target; l.Save(); } catch { }
                Check("a shortcut to a folder is followed, not handed to File Explorer", string.Equals(MainWindow.FolderBehind(lnk), target, StringComparison.OrdinalIgnoreCase) && MainWindow.FolderBehind(Path.Combine(dir, "nope.txt")) == null);
                try { Directory.Delete(dir, true); } catch { }
            }
            {   // OneDrive must show in the sidebar even where its environment variables are missing (other PCs, or a DeskDrawer started before OneDrive)
                bool signedIn; using (var acc = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts")) signedIn = acc?.GetSubKeyNames().Any(n => acc.OpenSubKey(n)?.GetValue("UserFolder") is string f && Directory.Exists(f)) == true;
                var roots = MainWindow.CloudRoots(envToo: false);
                Check("OneDrive found from its own registry entries, without environment variables", !signedIn || roots.Count > 0, string.Join("; ", roots.Select(r => r.Path)));
            }
            Check("update: reads the checksum for this app's file", Updater.HashFor(sums, Updater.Asset) == new string('a', 64) && Updater.HashFor(sums, "Nope.exe") == null);
            string dated = sums + "# built " + Updater.Asset + " 20261125T101500Z\r\n# built Other-Setup.exe 2026-11-25\n";
            Check("update: reads when a release file was built, ignores a bad date, and the dates don't break the checksums",
                Updater.BuiltFor(dated, Updater.Asset.ToUpperInvariant()) == "20261125T101500Z" && Updater.BuiltFor(dated, "Other-Setup.exe") == null && Updater.BuiltFor(sums, Updater.Asset) == null && Updater.HashFor(dated, Updater.Asset) == new string('a', 64));
            Check("update: this build knows when it was built", Updater.SelfBuilt is { Length: 16 }, Updater.SelfBuilt ?? "(none)");
            Check("update: a build that knows its time is never offered an older or undated release (only a later one)",
                Updater.ReleaseNotNewer(null, "20261124T221200Z") && Updater.ReleaseNotNewer("20261120T100000Z", "20261124T221200Z") && Updater.ReleaseNotNewer("20261124T221200Z", "20261124T221200Z")
                && !Updater.ReleaseNotNewer("20261126T080000Z", "20261124T221200Z") && !Updater.ReleaseNotNewer(null, null));
            {   // install: a "dotnet build" copy (exe + dll + two .json) goes in whole; a single exe goes alone and clears an older build's dll; nothing is left half-copied
                string t = Path.Combine(Path.GetTempPath(), "desk-install-test-" + Guid.NewGuid().ToString("N")[..8]), from = Path.Combine(t, "build"), to = Path.Combine(t, "Programs"), one = Path.Combine(t, "single");
                try
                {
                    Directory.CreateDirectory(from); Directory.CreateDirectory(to); Directory.CreateDirectory(one);
                    foreach (var ext in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" }) File.WriteAllText(Path.Combine(from, "DeskDrawer" + ext), "new" + ext);
                    File.WriteAllText(Path.Combine(to, "DeskDrawer.exe"), "old");
                    var got = Setup.CopyIn(Path.Combine(from, "DeskDrawer.exe"), to);
                    bool whole = got.Count == 4 && File.ReadAllText(Path.Combine(to, "DeskDrawer.exe")) == "new.exe" && File.ReadAllText(Path.Combine(to, "DeskDrawer.dll")) == "new.dll" && !Directory.EnumerateFiles(to, "*.new").Any();
                    File.WriteAllText(Path.Combine(one, "DeskDrawer-Setup.exe"), "single");
                    var got2 = Setup.CopyIn(Path.Combine(one, "DeskDrawer-Setup.exe"), to);
                    bool single = got2.Count == 1 && File.ReadAllText(Path.Combine(to, "DeskDrawer.exe")) == "single" && !File.Exists(Path.Combine(to, "DeskDrawer.dll"));
                    Check("install: a build folder goes in whole, a single exe alone, never half", whole && single, $"whole {whole} single {single}");
                }
                finally { try { Directory.Delete(t, true); } catch { } }
            }
            if (Environment.GetEnvironmentVariable("DESK_UPDATE_BASE") != null)
            {
                bool got = Task.Run(() => Updater.UpdateNowAsync()).GetAwaiter().GetResult();   // no earlier check: Update now must look at the release list itself (a checksum remembered from an older check once made it reject the newest file)
                Check("update: looks again, downloads, verifies and (in a test) does not run it", got && Updater.LastDownload != null && System.IO.File.Exists(Updater.LastDownload), Updater.Status + " " + Updater.LastDownload);
                Task.Run(() => Updater.CheckAsync()).GetAwaiter().GetResult();
                Check("update: sees a different build in the release", Updater.Newer, Updater.Status);
            }
        }
        foreach (var (fitName, fitOk, fitDetail) in ScreenFit.Checks()) Check(fitName, fitOk, fitDetail);   // windows kept on their own screen, on pretend screen layouts
        string root = Path.Combine(Path.GetTempPath(), "deskdrawer-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            ShellOps.Silent = true;
            Directory.CreateDirectory(root); string a = Path.Combine(root, "a"), b = Path.Combine(root, "b"); Directory.CreateDirectory(a); Directory.CreateDirectory(b);
            string f1 = Path.Combine(a, "one.txt"), f2 = Path.Combine(a, "two.txt"); File.WriteAllText(f1, "1"); File.WriteAllText(f2, "2");

            {
                var s = new Settings { Theme = "teal", Tabs = { @"C:\a" }, Folders = { ["c:\\x"] = new FolderView { Group = "Date modified", Icon = 48 } } };
                string json = System.Text.Json.JsonSerializer.Serialize(s, SettingsJson.Default.Settings);
                var back = System.Text.Json.JsonSerializer.Deserialize(json, SettingsJson.Default.Settings)!;
                Check("settings file round trip", back.Theme == "teal" && back.Tabs.SequenceEqual(s.Tabs) && back.Folders["c:\\x"] is { Group: "Date modified", Icon: 48 } && json.Contains("\"Theme\": \"teal\""));
            }
            A11y.SelfTest(Check);   // keyboard and screen reader basics (A11y.cs)
            SplitTest((n, ok, x) => Check(n, ok, x));   // tabs and split view (SelfTest.Split.cs): the rules, then a real window off screen
            FreezeTest((n, ok, x) => Check(n, ok, x));   // SelfTest.Freezes.cs
            BrowseTest((n, ok, x) => Check(n, ok, x));   // SelfTest.Browse.cs
            FileBinTest((n, ok, x) => Check(n, ok, x));   // SelfTest.FileBin.cs
            OdfTest(Check);   // SelfTest.Odf.cs
            SearchDiskTest((n, ok, x) => Check(n, ok, x));   // SelfTest.SearchDisk.cs
        Check87Test((n, ok, x) => Check(n, ok, x));   // SelfTest.Check87.cs
            Check("delete: only a disk inside this PC has a Recycle Bin (not a network folder or a phone)",
                ShellOps.CanRecycle(f1) && !ShellOps.CanRecycle(@"\\localhost\C$\x.txt") && !ShellOps.CanRecycle(Mtp.Tag + "phone"));
            {   // undo of a move where two files of one name landed on each other: the survivor goes back to its own folder, or stays
                string ua = Path.Combine(root, "ua"), ub = Path.Combine(root, "ub"), uc = Path.Combine(root, "uc"); foreach (var d in new[] { ua, ub, uc }) Directory.CreateDirectory(d);
                string x = Path.Combine(ua, "r.txt"), y = Path.Combine(ub, "r.txt"), to = Path.Combine(uc, "r.txt"); File.WriteAllText(x, "from a"); File.WriteAllText(y, "from b, longer");
                var moved = new[] { (From: x, To: to, Sig: MainWindow.Sig(x)), (From: y, To: to, Sig: MainWindow.Sig(y)) };
                File.Delete(x); File.Move(y, to);
                var (back, left) = MainWindow.PlanMoveBack(moved);
                Check("undo move, same name: the survivor goes back to its own folder", back.Count == 1 && back[0].From == y && left == 1);
                File.WriteAllText(to, "edited since");
                (back, left) = MainWindow.PlanMoveBack(moved);
                Check("undo move, same name: left alone when it can't be told whose it is", back.Count == 0 && left == 2);
                foreach (var d in new[] { ua, ub, uc }) Directory.Delete(d, true);
            }
            Check("new folder name", Path.GetFileName(ShellOps.NewFolder(root)) == "New folder");
            Check("new folder, second one", Path.GetFileName(ShellOps.NewFolder(root)) == "New folder (2)");
            Check("new text file", File.Exists(ShellOps.NewTextFile(root)));

            Check("copy", ShellOps.Copy(new[] { f1, f2 }, b, IntPtr.Zero) && File.Exists(Path.Combine(b, "one.txt")) && File.Exists(f1), "(both copies exist)");
            Check("copy keep-both in same folder", ShellOps.Copy(new[] { f1 }, a, IntPtr.Zero, keepBothOnCollision: true) && Directory.GetFiles(a).Length == 3);
            Check("move", ShellOps.Move(new[] { f2 }, root, IntPtr.Zero) && File.Exists(Path.Combine(root, "two.txt")) && !File.Exists(f2));
            Check("recycle", ShellOps.Delete(new[] { Path.Combine(root, "two.txt") }, IntPtr.Zero) && !File.Exists(Path.Combine(root, "two.txt")));
            string rb = Path.Combine(root, "restore-me.txt"); File.WriteAllText(rb, "r");
            bool binned = ShellOps.Delete(new[] { rb }, IntPtr.Zero) && !File.Exists(rb);
            Check("delete can be undone from the Recycle Bin", binned && ShellOps.RestoreFromRecycleBin(new[] { rb }) && File.Exists(rb));
            string tmp = Path.Combine(root, "gone.txt"); File.WriteAllText(tmp, "x");
            Check("permanent delete", ShellOps.Delete(new[] { tmp }, IntPtr.Zero, permanent: true) && !File.Exists(tmp));

            ShellOps.SetClipboard(new[] { f1 }, cut: true);
            var clip = ShellOps.ReadClipboard();
            Check("clipboard cut round-trip", clip is { Cut: true } c && c.Paths.Count == 1 && c.Paths[0] == f1);
            ShellOps.SetClipboard(new[] { f1, Path.Combine(b, "one.txt") }, cut: false);
            clip = ShellOps.ReadClipboard();
            Check("clipboard copy round-trip", clip is { Cut: false } c2 && c2.Paths.Count == 2);

            int n = ShellMenu.CountItems(new[] { f1 }, IntPtr.Zero);
            Check("shell menu builds for a file", n > 3, $"({n} entries)");
            n = ShellMenu.CountItems(new[] { a }, IntPtr.Zero);
            Check("shell menu builds for a folder", n > 3, $"({n} entries)");

            var swOpen = System.Diagnostics.Stopwatch.StartNew();
            var asyncOpen = ShellMenu.OpenAsync(IntPtr.Zero, new[] { f1 }, false); long handBack = swOpen.ElapsedMilliseconds;
            Check("shell menu is built off the UI thread (call returns at once)", handBack < 100, $"({handBack} ms; the build itself took {(asyncOpen.Wait(20000) ? swOpen.ElapsedMilliseconds : -1)} ms)");
            asyncOpen.Result?.Dispose();
            using (var sess = ShellMenu.Open(IntPtr.Zero, new[] { f1 }, extended: false))
            {
                int named = 0, sub = 0, icons = 0; if (sess != null) foreach (var e in sess.Items) { if (!e.Separator) named++; if (e.Children != null) sub++; if (e.Icon != null) icons++; }
                Check("shell menu as data (themed 'more options')", sess != null && named >= 4, $"({named} items, {sub} submenus, {icons} icons: " + string.Join(", ", sess?.Items.Where(x => !x.Separator).Take(8).Select(x => x.Text) ?? Array.Empty<string>()) + ")");
            }

            ShellMenu.WarmUp(); for (int i = 0; i < 200 && ShellMenu.FolderSample == null; i++) Thread.Sleep(100);
            // "Send to" is what people use, so it must be there whenever Windows puts it in the menu; a machine where Windows doesn't (GitHub's) is checked with another submenu
            bool offered = ShellMenu.TopNames(new[] { f1 }).Contains("Send to");
            Check("DIAG send to (test file)", true, "(" + string.Join(" / ", ShellMenu.Probe(new[] { f1 })) + ")");
            Check("DIAG send to (sample)", true, "(" + string.Join(" / ", ShellMenu.Probe(new[] { System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DeskDrawer menu sample", "sample.txt") })) + " | SendTo folder: " + string.Join(", ", System.IO.Directory.GetFiles(Environment.GetFolderPath(Environment.SpecialFolder.SendTo)).Select(System.IO.Path.GetFileName)) + ")");
            var top = ShellMenu.FileSample?.FirstOrDefault(x => offered ? x.Text == "Send to" : x.Children != null);
            var send = top?.Children?.FirstOrDefault(x => !x.Separator);
            Check("More options: Windows entries are read ahead and found by name", ShellMenu.FileSample != null && ShellMenu.FolderSample != null && send != null && ShellMenu.Find(ShellMenu.FileSample, new[] { top!.Text.ToLowerInvariant(), send.Text }) == send && ShellMenu.Find(ShellMenu.FileSample, new[] { "no such entry" }) == null, $"(Send to in Windows' menu: {offered}; {ShellMenu.FileSample?.Count(x => !x.Separator)} for a file: " + string.Join(", ", ShellMenu.FileSample?.Where(x => !x.Separator).Select(x => x.Text) ?? Array.Empty<string>()) + ")");

            using (var run = ShellMenu.OpenAsync(IntPtr.Zero, new[] { f1 }, false).Result)
            {
                var shortcut = run == null ? null : ShellMenu.Find(run.Items, new[] { "Create shortcut" });
                int before = Directory.GetFiles(Path.GetDirectoryName(f1)!, "*.lnk").Length;
                if (shortcut != null) run!.Invoke(shortcut.Id, 0, 0);
                for (int i = 0; i < 100 && Directory.GetFiles(Path.GetDirectoryName(f1)!, "*.lnk").Length == before; i++) { var wait = new System.Windows.Threading.DispatcherFrame(); var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) }; tick.Tick += (_, _) => { tick.Stop(); wait.Continue = false; }; tick.Start(); System.Windows.Threading.Dispatcher.PushFrame(wait); }   // keep pumping: the shell calls back into this thread
                Check("More options: an entry picked by name runs (Create shortcut)", Directory.GetFiles(Path.GetDirectoryName(f1)!, "*.lnk").Length == before + 1, $"(entry found {shortcut != null}, file there {File.Exists(f1)}, id {shortcut?.Id})");
            }

            {   // Open with: the app list comes from Windows' own handler list, and the window is built from it
                var swOw = System.Diagnostics.Stopwatch.StartNew(); var apps = OpenWithApps.EnumerateAsync(".txt").Result; long owMs = swOw.ElapsedMilliseconds;
                Check("Open with: apps for .txt are listed with names (and Notepad among them)", apps.Count > 0 && apps.All(a => a.Ui.Length > 0) && apps.Any(a => a.Ui.Contains("Notepad", StringComparison.OrdinalIgnoreCase)), $"({apps.Count} apps, {apps.Count(a => a.Recommended)} recommended, {apps.Count(a => a.Icon != null)} icons, first list {owMs} ms: " + string.Join(", ", apps.Take(6).Select(a => a.Ui)) + ")");
                Check("Open with: recommended apps come first", apps.SkipWhile(a => a.Recommended).All(a => !a.Recommended));
                Check("Open with: a type with no extension lists nothing, a made-up one has no app", OpenWithApps.EnumerateAsync("").Result.Count == 0 && !OpenWithApps.HasApp(Path.Combine(Path.GetTempPath(), "x.zzqq9")) && OpenWithApps.HasApp(Path.Combine(Path.GetTempPath(), "x.txt")));
                var swOw2 = System.Diagnostics.Stopwatch.StartNew(); var warm = OpenWithApps.EnumerateAsync(".txt").Result; long owMs2 = swOw2.ElapsedMilliseconds;
                Check("Open with: once asked for ahead (menu open), the list is there at once", owMs2 < 20, $"({owMs2} ms; {OpenWithApps.Trace})");
                var swWin = System.Diagnostics.Stopwatch.StartNew(); var owWin = new OpenWithWindow(Path.Combine(Path.GetTempPath(), "x.txt"), warm, _ => { }); long winMs = swWin.ElapsedMilliseconds;
                {   // the app search
                    var names = new[] { "Visual Studio Code", "Notepad", "Code Blocks", "Barcode" };
                    var r1 = OpenWithApps.Rank(names, x => x, "code"); var r2 = OpenWithApps.Rank(names, x => x, "studio CODE");
                    Check("Open with search: name start, then word start, then anywhere; every word must match; empty finds nothing", r1.SequenceEqual(new[] { "Code Blocks", "Visual Studio Code", "Barcode" }) && r2.SequenceEqual(new[] { "Visual Studio Code" }) && OpenWithApps.Rank(names, x => x, "  ").Count == 0);
                    var swIx = System.Diagnostics.Stopwatch.StartNew(); var ix = OpenWithApps.IndexAsync().Result; long ixMs = swIx.ElapsedMilliseconds;
                    Check("Open with search: every installed app is indexed (Start menu + App Paths), no uninstallers", ix.Count > 20 && ix.All(a => File.Exists(a.Exe) && a.Name.Length > 0 && !a.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) && ix.Select(a => a.Exe).Distinct(StringComparer.OrdinalIgnoreCase).Count() == ix.Count, $"({ix.Count} apps in {ixMs} ms, e.g. {string.Join(", ", ix.Take(5).Select(a => a.Name))})");
                    owWin.SetIndex(ix); owWin.SetQuery("zzqqxx9"); int none = owWin.RowCount; owWin.SetQuery(""); int all = owWin.RowCount;
                    Check("Open with search: a query with no match leaves only 'look for another app'; clearing it brings the list back", none == 1 && all == warm.Count + 1, $"({none}, {all})");
                    owWin.SetQuery(ix.Count > 0 ? ix[0].Name : "a"); Check("Open with search: typing an installed app's name finds it", owWin.RowCount >= 2, $"({owWin.RowCount} rows for '{(ix.Count > 0 ? ix[0].Name : "a")}')"); owWin.SetQuery("");
                }
                Check("Open with: the window builds with a row per app plus 'look for another app', quickly", owWin.RowCount == warm.Count + 1 && winMs < 100, $"({winMs} ms)");
            }
            Check("submenus: the preferred side when both fit, else the side with room", !MainWindow.SubmenuGoesRight(900, 900, 600, false) && MainWindow.SubmenuGoesRight(100, 1500, 600, false) && !MainWindow.SubmenuGoesRight(1500, 100, 600, true) && MainWindow.SubmenuGoesRight(200, 300, 600, false));
            Check("More options: OneDrive entries only inside a OneDrive folder", Environment.GetEnvironmentVariable("OneDrive") is not { Length: > 0 } od || MainWindow.InOneDrive(Path.Combine(od, "x.txt")) && !MainWindow.InOneDrive(od + "x.txt") && !MainWindow.InOneDrive(f1));
            var kinds = ShellNew.ReadNow();
            Check("New menu types from the registry", kinds.Count >= 3 && kinds.Any(k => k.Ext == ".txt"), $"({kinds.Count}: {string.Join(", ", kinds.Take(8).Select(k => k.Name))}...)");
            if (kinds.FirstOrDefault(k => k.Ext == ".zip") is { } zk)
            {
                string made = ShellNew.Create(zk, root); bool okZip = false;
                try { using var z = System.IO.Compression.ZipFile.OpenRead(made); okZip = z.Entries.Count == 0; } catch { }
                Check("New > Compressed (zipped) Folder is a valid empty zip", okZip);
            }
            Instance.PipeName += "-selftest" + Environment.ProcessId;   // never the real one: that would open tabs in the DeskDrawer you are using
            Check("kept-ready claim: only the first start gets it", Instance.Claim() && !Instance.Claim());
            Instance.Listen();   // as Program does, before there is a window
            bool early = Instance.HandOff(new[] { "shell:Home" });
            Thread.Sleep(200);
            List<string>? waited = null; var first = new System.Windows.Threading.DispatcherFrame();
            var stop = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; stop.Tick += (_, _) => first.Continue = false; stop.Start();
            Instance.Listen(p => { waited = p; first.Continue = false; });
            System.Windows.Threading.Dispatcher.PushFrame(first); stop.Stop();
            Check("asked while the window was still loading: kept, then delivered", early && waited is ["shell:Home"], waited == null ? "(nothing arrived)" : string.Join(", ", waited));
            {   // the second start is another process: this thread must stay free to answer it
                var second = Task.Run(() => Instance.HandOffAndWait(Array.Empty<string>(), 500));
                var pump = new System.Windows.Threading.DispatcherFrame(); second.ContinueWith(_ => pump.Continue = false); System.Windows.Threading.Dispatcher.PushFrame(pump);
                Check("a ready copy answers a waiting second start at once", second.Result);
                var sw = System.Diagnostics.Stopwatch.StartNew(); bool taken = Instance.HandOffAndWait(Array.Empty<string>(), 500);   // here the window thread cannot answer
                Check("a copy that does not answer: the second start gives up and opens its own window", !taken && sw.ElapsedMilliseconds < Instance.AnswerMs + 1500, $"({sw.ElapsedMilliseconds} ms)");
            }
            Check("a request whose sender gave up is not opened twice; settings and --quit are kept",
                Instance.Wanted(new() { "x" }, 0) && !Instance.Wanted(new() { "x" }, Instance.StaleMs) && !Instance.Wanted(new(), Instance.StaleMs) && Instance.Wanted(new() { "--quit" }, 1_000_000) && Instance.StaleMs > Instance.SenderWaitMs);
            List<string>? got = null; var frame = new System.Windows.Threading.DispatcherFrame();
            Instance.Listen(p => { got = p; frame.Continue = false; });
            var limit = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; limit.Tick += (_, _) => frame.Continue = false; limit.Start();
            for (int w = 0; w < 40 && !Instance.IsRunning(); w++) Thread.Sleep(50);   // the listener creates its pipe on its own thread
            bool handed = Instance.HandOff(new[] { root, "shell:Home" });
            System.Windows.Threading.Dispatcher.PushFrame(frame); limit.Stop();
            Check("second launch hands its folders to the open window", handed && got != null && got.SequenceEqual(new[] { root, "shell:Home" }), got == null ? "(nothing arrived)" : "");
            Check("natural sort", Native.StrCmpLogicalW("file2", "file10") < 0);
            Check("size text", FileEntry.FormatSize(1) == "1 B" && FileEntry.FormatSize(0) == "0 B" && FileEntry.FormatSize(1536) == "2 KB" && FileEntry.FormatSize(1 << 20) == "1.0 MB" && FileEntry.FormatSize(3L << 30) == "3.0 GB" && FileEntry.FormatSize(20_000_000) == "19.1 MB");
        }
        catch (Exception ex) { Check("no exception", false, ex.ToString()); }
        finally { try { Directory.Delete(root, true); } catch { } }
        {   // F2 on several files: one name, numbered, own extensions kept, taken numbers skipped
            var plan = MainWindow.BatchPlan(new[] { ("x/a.jpg", false), ("x/b.png", false), ("x/c.jpg", false) }, "Trip.jpg", p => p.EndsWith("Trip (2).png"));
            Check("renaming a group numbers the files and keeps each extension", plan.Select(p => Path.GetFileName(p.To)).SequenceEqual(new[] { "Trip (1).jpg", "Trip (3).png", "Trip (4).jpg" }), string.Join(", ", plan.Select(p => Path.GetFileName(p.To))));
        }
        {   // a Save As dialog in Downloads shows only "Downloads" (in the system's language): the picker must open there, not wherever DeskDrawer is
            string dl = MainWindow.KnownDownloads(); var fi = new Native.SHFILEINFO(); Native.SHGetFileInfo(dl, 0, ref fi, (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_DISPLAYNAME);
            string shown = fi.szDisplayName ?? "", got = DialogSwitch.FolderPathOf(shown);
            Check("save as: a known folder shown by its name is found as a path", string.Equals(got, dl, StringComparison.OrdinalIgnoreCase) && DialogSwitch.FolderPathOf(@"C:\Windows") == @"C:\Windows" && DialogSwitch.FolderPathOf("") == "" && DialogSwitch.FolderPathOf("This PC") == "", $"\"{shown}\" -> \"{got}\"");
        }
        {   // the picker (DeskDrawer in place of an app's Open / Save dialog): file types, typed names, what the app's dialog is given, its size
            bool pats = DialogSwitch.PatternsOf("Word Documents (*.docx;*.doc)").SequenceEqual(new[] { "*.docx", "*.doc" }) && DialogSwitch.PatternsOf("All Files (*.*)").Length == 0 && DialogSwitch.PatternsOf("*.txt").SequenceEqual(new[] { "*.txt" })
                && DialogSwitch.PatternsOf("Images (*.png, *.jpg)").SequenceEqual(new[] { "*.png", "*.jpg" }) && DialogSwitch.PatternsOf("Text").Length == 0;
            Check("picker: file types read from the dialog's list", pats, string.Join(";", DialogSwitch.PatternsOf("Images (*.png, *.jpg)")));
            string[] docx = { "*.docx", "*.doc" }, pdf = { "*.pdf" };
            bool swap = MainWindow.SwapExt("report.docx", docx, pdf) == "report.pdf" && MainWindow.SwapExt("REPORT.DOCX", docx, pdf) == "REPORT.pdf" && MainWindow.SwapExt("notes.txt", docx, pdf) == null
                && MainWindow.SwapExt("\"a.docx\" \"b.docx\"", docx, pdf) == null && MainWindow.SwapExt("report.docx", docx, Array.Empty<string>()) == null;
            Check("picker: saving as another type changes the name's extension", swap, MainWindow.SwapExt("REPORT.DOCX", docx, pdf) ?? "(none)");
            Check("picker: one typed name, or several in quotes", MainWindow.PickNames("\"a b.txt\" \"c.txt\"").SequenceEqual(new[] { "a b.txt", "c.txt" }) && MainWindow.PickNames("plain name.txt").SequenceEqual(new[] { "plain name.txt" }));
            Check("picker: delete questions and message boxes are never made see-through, file dialogs are",
                !DialogSwitch.CouldBeFileDialog(unchecked((int)0x86C80284)) && !DialogSwitch.CouldBeFileDialog(unchecked((int)0x84C801C5)) && !DialogSwitch.CouldBeFileDialog(unchecked((int)0x86C80084))
                && DialogSwitch.CouldBeFileDialog(unchecked((int)0x86CC02C4)) && DialogSwitch.CouldBeFileDialog(unchecked((int)0x86CC00C4)) && DialogSwitch.CouldBeFileDialog(unchecked((int)0x86C800C4)));
            bool shows = MainWindow.PickMatches("a.docx", false, false, false, docx) && !MainWindow.PickMatches("a.txt", false, false, false, docx) && MainWindow.PickMatches("sub", true, false, false, docx) && MainWindow.PickMatches("A.DOCX", false, false, false, docx)
                && MainWindow.PickMatches("a.txt", false, false, true, docx) && !MainWindow.PickMatches("a.txt", false, true, true, docx) && MainWindow.PickMatches("a.txt", false, false, false, Array.Empty<string>());
            Check("picker: shows folders and the files of the chosen type", shows);
            Check("picker: the name is selected without its extension", MainWindow.StemLength("report.docx") == 6 && MainWindow.StemLength(".gitignore") == 10 && MainWindow.StemLength("noext") == 5 && MainWindow.StemLength("\"a.txt\" \"b.txt\"") == 15);
            var two = new List<string> { @"C:\x\a.txt", @"c:\X\b.txt" };
            bool answer = DialogSwitch.AnswerText(two) == "\"C:\\x\\a.txt\" \"c:\\X\\b.txt\"" && DialogSwitch.AnswerText(new List<string> { @"C:\x\a.txt", @"C:\y\b.txt" }) == @"C:\x\a.txt" && DialogSwitch.AnswerText(new List<string> { @"C:\x\a b.txt" }) == @"C:\x\a b.txt";
            Check("picker: what the app's dialog is given (several files from one folder in quotes, else the first)", answer, DialogSwitch.AnswerText(two));
            bool size = MainWindow.PickSize(1920, 1032, 1, 400, 300) == (820, 560) && MainWindow.PickSize(2880, 1824, 1.5, 400, 300) == (1230, 840) && MainWindow.PickSize(1366, 600, 1, 400, 300) == (819, 420) && MainWindow.PickSize(1920, 1032, 1, 1000, 700) == (1000, 700)
                && MainWindow.PickSize(2880, 1824, 1.5, 400, 300, 600, 400) == (900, 600) && MainWindow.PickSize(2880, 1824, 1.5, 400, 300, 100, 100) == (720, 540) && MainWindow.PickSize(1920, 1032, 1, 400, 300, 5000, 5000) == (1896, 1008);
            Check("picker: its size on small, large and scaled screens, and the size you gave it", size, MainWindow.PickSize(2880, 1824, 1.5, 400, 300).ToString());
        }
        {   // colours: what each theme id means and the colours it gives. DeskBar's and DeskTune's self-tests check the very same table, so the three apps look like one.
            uint[] ins = { 0x1167C4, 0x0A4096, 0x4CC2FF, 0xFFFFFF, 0x000000, 0x2BB673 };   // the accent, a background, a light accent, white, black, a green (greens never move)
            var rows = new (string Id, uint[] Want)[] {   // 0xAARRGGBB
                ("pink", new uint[] { 0xFFC67299, 0xFFC46890, 0xFFFA6AC2, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }), ("blue", new uint[] { 0xFF1167C4, 0xFF0A4096, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }),
                ("teal", new uint[] { 0xFF11C4AE, 0xFF0A9688, 0xFF4CFFE1, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }), ("red:30", new uint[] { 0xFFC4112D, 0xFF960A1D, 0xFFFF4C70, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }),
                ("black", new uint[] { 0xFF353535, 0xFF282828, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }), ("white", new uint[] { 0xFFDFDFDF, 0xFFE7E7E7, 0xFF009DEE, 0xFF1B1B1B, 0xFFFFFFFF, 0xFF2BB673 }),
                ("glass", new uint[] { 0x3D202020, 0x3D181818, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }), ("custom:200", new uint[] { 0xFF1193C4, 0xFF0A6C96, 0xFF4CD6FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }),
                ("custom:120:40:50:60", new uint[] { 0xFF285B25, 0xFF1C451B, 0xFF82D279, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }),
                ("dark", new uint[] { 0xFF02010C, 0xFF020109, 0xFF584CFF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673 }), ("light", new uint[] { 0xFFDDEDFF, 0xFFE5F1FF, 0xFF009DEE, 0xFF1B1B1B, 0xFFFFFFFF, 0xFF2BB673 }),
            };
            var bad = new StringBuilder();
            foreach (var (id, want) in rows)
            {
                Theme.Load(id);
                for (int i = 0; i < ins.Length; i++)
                {
                    var c = Theme.Col(ins[i]); int[] got = { c.A, c.R, c.G, c.B }; bool near = true;
                    for (int k = 0; k < 4; k++) near &= Math.Abs(got[k] - (int)((want[i] >> (24 - 8 * k)) & 255)) <= 2;   // double here, float in DeskBar: a step or two apart at most
                    if (!near) bad.Append($"{id} {ins[i]:X6} gave {c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}, want {want[i]:X8}; ");
                }
            }
            Check("colours: every theme gives the suite's colours (the table all three apps check)", bad.Length == 0, bad.ToString());
            Theme.Load("blue:40"); bool ia = Theme.Current.Id == "blue" && Theme.Grad == 40 && Theme.FullId == "blue:40";
            Theme.Load("custom:-30"); bool ib = Theme.Current.Hue == 330 && Theme.Grad == -1;
            Theme.Load("custom:200:150:120:-5"); bool ic = Theme.Current.Hue == 200 && Theme.Grad == 100 && Theme.Current.Sat == 1 && Theme.Current.Val == 0;
            Theme.Load("PURPLE"); bool id2 = Theme.Current.Id == "purple" && Theme.Grad == -1;
            Check("colours: theme ids are read the same way as in DeskBar", ia && ib && ic && id2, $"blue:40 {ia}, custom:-30 {ib}, clamped {ic}, PURPLE {id2}");
            Theme.Load("nonsense"); string broken = Theme.Current.Id; Theme.Load("x:40"); string broken2 = Theme.Current.Id; Theme.Load(""); string none = Theme.Current.Id;
            Check("colours: a broken theme name falls back to Blue, as in DeskBar (no theme at all: Dark)", broken == "blue" && broken2 == "blue" && none == "dark", $"{broken} {broken2} {none}");
            Theme.Load(null); var dk = (Theme.Current.Hue, Theme.Current.Sat, Theme.Current.Val, Theme.Grad, Theme.FadeHue, Theme.Col(0x0A4096)); Theme.Load("custom:250:54:100:6:0:223");
            Check("colours: nothing chosen = the Dark colour, with its fade, as DeskBar", dk == (Theme.Current.Hue, Theme.Current.Sat, Theme.Current.Val, Theme.Grad, Theme.FadeHue, Theme.Col(0x0A4096)), dk.ToString());
            Check("colour picker: Light left untouched stays Light, White stays White", Theme.ColourId(0.04, "light", false, 212, 0, 100) == "light" && Theme.ColourId(0.04, null, false, 212, 0, 100) == "white" && Theme.ColourId(0.04, "light", true, 212, 0, 100) == "white", "");
            Check("colour picker: the colour and the fade are rounded as DeskBar rounds them", Theme.ColourId(0.25, null, true, 199.6, 39.5, 100) == "custom:200:40" && Theme.ColourId(0.25, null, true, 200.4, 0.4, 100) == "custom:200:0", Theme.ColourId(0.25, null, true, 199.6, 39.5, 100));
            Check("colour picker: softness and the fade colour go into the id, as DeskBar writes them", Theme.ColourId(0.25, null, true, 200, 40, 100, 30, -1) == "custom:200:40:100:100:30:-1" && Theme.ColourId(0.25, null, true, 200, 40, 100, 0, 90) == "custom:200:40:100:100:0:90", Theme.ColourId(0.25, null, true, 200, 40, 100, 30, 90));
            Check("colour picker: match my wallpaper picks the nearest colour, none for a grey picture", Theme.ThemeForPixels(new byte[] { 40, 30, 200, 255 }) == "red" && Theme.ThemeForPixels(new byte[] { 128, 128, 128, 255 }) == null, Theme.ThemeForPixels(new byte[] { 40, 30, 200, 255 }) ?? "none");
            bool ends = Theme.ColourId(0.05, null, true, 200, 30, 100) == "white" && Theme.ColourId(0.95, "blue", false, 200, 30, 100) == "black";
            bool named = Theme.ColourId(0.25, "blue", false, 205, 40, 100) == "blue:40" && Theme.ColourId(0.25, "blue", true, 200, 0, 100) == "custom:200:0" && Theme.ColourId(0.25, null, true, 200, 40, 80) == "custom:200:40:80:100";
            Check("colour picker: the ids it makes (black and white ends, a ready-made colour with a fade, a custom one)", ends && named, Theme.ColourId(0.25, null, true, 200, 40, 80));
            var back = new StringBuilder();   // open the picker on a colour and press OK without touching it: the same colour comes back
            foreach (var cid in new[] { "custom:120:40:50:60", "custom:200:0", "custom:10:25:100:30", "black", "white" })
            {
                Theme.Load(cid); var got = Theme.ColourId(Theme.LightStart(Theme.Current), null, false, Theme.Current.Hue, Theme.Grad > 0 ? Theme.Grad : 0, Theme.Current.Sat * 100);
                if (got != cid) back.Append($"{cid} -> {got}; ");
            }
            Check("colour picker: reopened on a colour, it gives the same colour back", back.Length == 0, back.ToString());
            Theme.Load("black");
        }
        {   // the first colour: Windows' app mode when none was ever chosen, remembered; 4.10's saved choices stay
            string? wasDir = Environment.GetEnvironmentVariable("DESK_DIR"), wasLight = Environment.GetEnvironmentVariable("DESK_APPS_LIGHT");
            string pcs = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "desk-first-" + Guid.NewGuid().ToString("N")[..8]); int n = 0;
            string Run(string light, string? theme = null, string? bar = null, string? drawer = null)
            {
                string pc = System.IO.Path.Combine(pcs, (++n).ToString()), desk = System.IO.Path.Combine(pc, "Desk");
                foreach (var (app, saved) in new[] { ("DeskBar3", bar), ("DeskDrawer", drawer) })
                    if (saved != null) { System.IO.Directory.CreateDirectory(System.IO.Path.Combine(pc, app)); System.IO.File.WriteAllText(System.IO.Path.Combine(pc, app, "settings.json"), "{\"Theme\": \"" + saved + "\"}"); }
                if (theme != null) { System.IO.Directory.CreateDirectory(desk); System.IO.File.WriteAllText(System.IO.Path.Combine(desk, "theme.txt"), theme); }
                Environment.SetEnvironmentVariable("DESK_DIR", desk); Environment.SetEnvironmentVariable("DESK_APPS_LIGHT", light);
                SharedTheme.First(); return SharedTheme.Read() ?? "(none)";
            }
            try
            {
                string l = Run("1"), d = Run("0"), m = Run("missing");
                Check("first colour: a fresh PC follows Windows' app mode (no value = light)", l == "light" && d == "dark" && m == "light", $"{l} {d} {m}");
                string before = Run("1"); Environment.SetEnvironmentVariable("DESK_APPS_LIGHT", "0"); SharedTheme.First();
                Check("first colour: decided once, Windows changing later does not flip it", before == "light" && SharedTheme.Read() == "light", SharedTheme.Read() ?? "");
                string a = Run("1", bar: "", drawer: "black"), b = Run("1", drawer: "teal"), c = Run("1", bar: "blue", drawer: "black"), e = Run("0", theme: "light"), f = Run("1", theme: "custom:250:54:100:6:0:223");
                Check("first colour: 4.10's own default is not a choice, a picked colour stays", a == "light" && b == "teal" && c == "blue" && e == "light" && f == "custom:250:54:100:6:0:223", $"{a} {b} {c} {e} {f}");
                Run("1"); string dir = Environment.GetEnvironmentVariable("DESK_DIR")!; System.IO.File.Delete(SharedTheme.File);
                System.Threading.Tasks.Parallel.For(0, 8, _ => SharedTheme.First());
                Check("first colour: started at once, one answer and nothing left over", SharedTheme.Read() == "light" && System.IO.Directory.GetFiles(dir).Length == 1, string.Join(" ", System.IO.Directory.GetFiles(dir).Select(System.IO.Path.GetFileName)));
            }
            finally { Environment.SetEnvironmentVariable("DESK_DIR", wasDir); Environment.SetEnvironmentVariable("DESK_APPS_LIGHT", wasLight); try { System.IO.Directory.Delete(pcs, true); } catch { } }
        }
        {   // one colour for every app, or each app its own: the files DeskBar writes, read the way DeskBar reads them (in the test's own folder, never the real one)
            string? realDir = Environment.GetEnvironmentVariable("DESK_DIR"); string dir = Path.Combine(Path.GetTempPath(), "desk-selftest-" + Guid.NewGuid().ToString("N")[..8]);
            Environment.SetEnvironmentVariable("DESK_DIR", dir);
            try
            {
                string all = Path.Combine(dir, "theme.txt"), own = Path.Combine(dir, "theme-" + SharedTheme.App + ".txt"), bar = Path.Combine(dir, "theme-deskbar.txt");
                bool inTest = SharedTheme.File == all, none = SharedTheme.Read() == null;
                SharedTheme.Write("teal"); bool one = File.ReadAllText(all) == "teal" && SharedTheme.Read() == "teal" && !File.Exists(own);
                File.WriteAllText(own, "teal"); File.WriteAllText(bar, "teal");   // "Same colour for every app" turned off in DeskBar: every app gets its own file, starting from the suite's colour
                SharedTheme.Write("custom:120:40"); bool sep = File.ReadAllText(own) == "custom:120:40" && File.ReadAllText(all) == "teal" && File.ReadAllText(bar) == "teal" && SharedTheme.Read() == "custom:120:40";
                File.Delete(own); SharedTheme.Write("green"); bool mine = File.ReadAllText(own) == "green" && File.ReadAllText(all) == "teal";   // separate, but this app's own file is missing: its pick is still only its own
                File.Delete(own); File.Delete(bar);   // turned back on: DeskBar removes the apps' own files
                bool again = SharedTheme.Read() == "teal";
                File.WriteAllText(all, "  pink\r\n"); File.WriteAllText(own, new string('x', 300));
                bool tidy = SharedTheme.Read() == "pink";
                Check("shared colours: one for all, or each app its own (read and written as DeskBar does)", inTest && none && one && sep && mine && again && tidy, $"own folder {inTest}, empty {none}, one {one}, separate {sep}, own file missing {mine}, one again {again}, untidy files {tidy}");
            }
            catch (Exception ex) { Check("shared colours: no exception", false, ex.Message); }
            finally { Environment.SetEnvironmentVariable("DESK_DIR", realDir); try { Directory.Delete(dir, true); } catch { } }
        }
        { var (l, r) = MainWindow.Halves(0, 0, 1921, 1040); Check("side by side splits a screen into two halves that cover it", l == "0,0,960,1040" && r == "960,0,961,1040", l + " | " + r); }
        DialogSafety((n, ok, x) => Check(n, ok, x));   // SelfTest.Guard.cs
        ArchiveChecks((n, ok, x) => Check(n, ok, x));   // SelfTest.Archive.cs
        DialogStyler((n, ok, x) => Check(n, ok, x));   // SelfTest.Styler.cs
        PickFolderMode((n, ok, x) => Check(n, ok, x));
        PlacesChecks((n, ok, x) => Check(n, ok, x));   // SelfTest.Places.cs
        {   // a broken settings file: kept aside as .unreadable, the copy from the save before is used; a file held open by another program is waited for, never written over
            string d = Path.Combine(Path.GetTempPath(), "dd-settings-test-" + Environment.ProcessId); Directory.CreateDirectory(d); string f = Path.Combine(d, "settings.json");
            try
            {
                new Settings { Tabs = { @"C:\one" } }.SaveTo(f); new Settings { Tabs = { @"C:\good" } }.SaveTo(f); new Settings { Tabs = { @"C:\third" } }.SaveTo(f);   // the spare copy now holds C:\good
                File.WriteAllText(f, "{ \"Tabs\": [ \"C:\\\\cut");
                var a = Settings.ReadFrom(f, out bool rec1); bool aside = File.ReadAllText(f + ".unreadable").StartsWith("{ \"Tabs\": [");
                File.WriteAllBytes(f, new byte[64]); File.Delete(f + ".bak"); var z = Settings.ReadFrom(f, out bool rec2);   // zeros, no spare: the defaults
                File.WriteAllText(f, "null"); var n = Settings.ReadFrom(f, out bool rec3);
                new Settings { Tabs = { @"C:\held" } }.SaveTo(f); Settings h;
                using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) h = Settings.ReadFrom(f, out _);   // held open the whole time: no spare copy of "held" yet, so the defaults
                h.SaveTo(f); bool keptHeld = File.ReadAllText(f + ".unreadable").Contains("held");
                Check("settings: a broken file is kept aside and the copy from the save before is used", rec1 && a.Tabs.SequenceEqual(new[] { @"C:\good" }) && aside && rec2 && z.Tabs.Count == 0 && rec3 && keptHeld,
                    $"tabs {string.Join(",", a.Tabs)}, aside {aside}, held kept {keptHeld}");
            }
            catch (Exception ex) { Check("settings: a broken file is kept aside and the copy from the save before is used", false, ex.Message); }
            finally { try { Directory.Delete(d, true); } catch { } }
        }
        IndexSearchTest(Check);
        Check("eject: never offered for the Windows drive or a folder", !Eject.Can(Path.GetPathRoot(Environment.SystemDirectory)!) && !Eject.Can(Path.GetTempPath()));
        CardEjectTest(Check);
        foreach (var (n, ok, d) in LaunchCheck.Checks("deskdrawer", 1)) Check(n, ok, d);   // the Settings button's way to the Desk settings window (LaunchCheck.cs)
        TidyBin();
        sb.AppendLine($"{fail} failure(s)");
        File.WriteAllText(reportFile, sb.ToString());
        return fail;
    }

    /// What the checks left in the Recycle Bin goes: items and bare records ($I with no $R) that came from a test folder under Temp. Thousands had piled up.
    private static void TidyBin()
    {
        var temp = Path.GetTempPath();
        bool Ours(string from) => from.StartsWith(temp + "dd-", StringComparison.OrdinalIgnoreCase) || from.StartsWith(temp + "deskdrawer-", StringComparison.OrdinalIgnoreCase);
        var items = Places.BinItems().Where(x => Ours(x.From)).Select(x => x.Key).ToList();
        if (items.Count > 0) ShellOps.Delete(items, IntPtr.Zero, permanent: true, alreadyAsked: true);
        foreach (var sid in Directory.GetDirectories(Path.Combine(Path.GetPathRoot(temp)!, "$Recycle.Bin")))
            try
            {
                foreach (var record in Directory.GetFiles(sid, "$I*"))
                {
                    var data = Path.Combine(sid, "$R" + Path.GetFileName(record)[2..]);
                    if (File.Exists(data) || Directory.Exists(data)) continue;
                    var b = File.ReadAllBytes(record);
                    if (b.Length > 28 && Ours(Encoding.Unicode.GetString(b, 28, b.Length - 28))) File.Delete(record);
                }
            }
            catch { }   // another account's bin
    }

    /// --dialogtest report.txt: opens a real Save dialog in another process (PowerShell), makes it jump to a folder the way the "DeskDrawer folders"
    /// button does, reads the dialog's address bar, then closes it. Shows a dialog on screen for a few seconds, so it is not part of --selftest.
    public static int DialogTest(string reportFile)
    {
        string target = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic); string result;
        var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
            "-NoProfile -Command \"Add-Type -AssemblyName System.Windows.Forms; $d = New-Object System.Windows.Forms.SaveFileDialog; $d.InitialDirectory = 'C:\\Windows'; $d.FileName = 'keep-me.txt'; [void]$d.ShowDialog()\"") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            IntPtr dlg = IntPtr.Zero;
            for (int i = 0; i < 60 && dlg == IntPtr.Zero; i++) { Thread.Sleep(250); dlg = FindDialog(ps.Id); }
            if (dlg == IntPtr.Zero) result = "FAIL no dialog appeared";
            else
            {
                bool jumped = DialogSwitch.Jump(dlg, target);
                var frame = new System.Windows.Threading.DispatcherFrame(); var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                t.Tick += (_, _) => { t.Stop(); frame.Continue = false; }; t.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
                string addr = AddressOf(dlg), name = NameBoxOf(dlg);
                bool ok = jumped && addr.Contains(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase) && name == "keep-me.txt";
                result = (ok ? "PASS" : "FAIL") + $" dialog jump  (address: \"{addr}\", file name kept: \"{name}\")";
                PostMessage(dlg, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally { Thread.Sleep(500); try { if (!ps.HasExited) ps.Kill(); } catch { } }
        File.WriteAllText(reportFile, result);
        return result.StartsWith("PASS") ? 0 : 1;
    }

    private static IntPtr FindDialog(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) => { GetWindowThreadProcessId(h, out uint p); if (p == pid && IsWindowVisible(h) && DialogSwitchProbe(h) && DialogSwitch.FindNameBox(h) != IntPtr.Zero) { found = h; return false; } return true; }, IntPtr.Zero);
        return found;
    }

    // the same test DialogSwitch uses, minus its "not our own process" rule
    private static bool DialogSwitchProbe(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(64); GetClassName(h, sb, 64); if (sb.ToString() != "#32770") return false;
        bool view = false; EnumChildWindows(h, (c, _) => { var s = new System.Text.StringBuilder(64); GetClassName(c, s, 64); if (s.ToString() == "DUIViewWndClassName") view = true; return !view; }, IntPtr.Zero);
        return view;
    }

    private static string AddressOf(IntPtr dlg)
    {
        string addr = "";
        EnumChildWindows(dlg, (c, _) => { var s = new System.Text.StringBuilder(64); GetClassName(c, s, 64); if (s.ToString() == "ToolbarWindow32") { var t = new System.Text.StringBuilder(512); GetWindowText(c, t, 512); if (t.ToString().Contains(':')) { addr = t.ToString(); return false; } } return true; }, IntPtr.Zero);
        return addr;
    }

    private static string NameBoxOf(IntPtr dlg)
    {
        IntPtr c = DialogSwitch.FindNameBox(dlg); if (c == IntPtr.Zero) return "(no file-name box)";
        var t = new System.Text.StringBuilder(1024); SendMessage(c, 0x000D, (IntPtr)1024, t); return t.ToString();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr h, EnumProc f, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, System.Text.StringBuilder l);
}
