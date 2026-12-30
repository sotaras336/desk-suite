using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskTune;

/// DeskTune.exe --selftest report.txt: applies and undoes changes on its OWN test keys (HKCU\Software\DeskTuneSelfTest) with its own log file,
/// so nothing real on the PC is touched; then builds the real catalogue read-only.
public static class SelfTest
{
    const string TestKey = @"Software\DeskTuneSelfTest";

    public static int Run(string reportFile)
    {
        var sb = new StringBuilder(); int fail = 0;
        void Check(string name, bool ok, string extra = "") { sb.AppendLine((ok ? "PASS " : "FAIL ") + name + (extra.Length > 0 ? "  " + extra : "")); if (!ok) fail++; }
        foreach (var (fitName, fitOk, fitDetail) in ScreenFit.Checks()) Check(fitName, fitOk, fitDetail);   // windows kept on their own screen, on pretend screen layouts
        {   // the update check: reading the checksum list, and (only when a test points DESK_UPDATE_BASE at a local release folder) the whole check and a verified download that is not run
            string sums = new string('a', 64) + " *" + Updater.Asset + "\r\n" + new string('b', 64) + " *Other-Setup.exe\n";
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
                    foreach (var ext in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" }) File.WriteAllText(Path.Combine(from, "DeskTune" + ext), "new" + ext);
                    File.WriteAllText(Path.Combine(to, "DeskTune.exe"), "old");
                    var got = App.CopyIn(Path.Combine(from, "DeskTune.exe"), to);
                    bool whole = got.Count == 4 && File.ReadAllText(Path.Combine(to, "DeskTune.exe")) == "new.exe" && File.ReadAllText(Path.Combine(to, "DeskTune.dll")) == "new.dll" && !Directory.EnumerateFiles(to, "*.new").Any();
                    File.WriteAllText(Path.Combine(one, "DeskTune-Setup.exe"), "single");
                    var got2 = App.CopyIn(Path.Combine(one, "DeskTune-Setup.exe"), to);
                    bool single = got2.Count == 1 && File.ReadAllText(Path.Combine(to, "DeskTune.exe")) == "single" && !File.Exists(Path.Combine(to, "DeskTune.dll"));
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
        {   // ten tiny wheel messages (one touchpad swipe) move one notch in total, not ten
            var row = new System.Windows.Controls.Border { Height = 500 };
            var list = new System.Windows.Controls.ScrollViewer { Height = 80, Content = row };   // a list inside the page, like Show files
            var sv = new System.Windows.Controls.ScrollViewer { Width = 100, Height = 100, Content = new System.Windows.Controls.StackPanel { Children = { list, new System.Windows.Controls.Border { Height = 5000 } } } };
            Wheel.Attach(sv); sv.Measure(new System.Windows.Size(100, 100)); sv.Arrange(new System.Windows.Rect(0, 0, 100, 100)); sv.UpdateLayout();
            for (int i = 0; i < 10; i++) sv.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -12) { RoutedEvent = System.Windows.UIElement.PreviewMouseWheelEvent });
            sv.UpdateLayout();
            Check("wheel: a touchpad swipe moves one notch, not ten", Math.Abs(sv.VerticalOffset - Wheel.Px(120)) < 0.5 && Wheel.Px(120) >= 16, $"{sv.VerticalOffset} px");
            var over = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = System.Windows.UIElement.PreviewMouseWheelEvent };
            row.RaiseEvent(over);
            Check("wheel: a list inside the page keeps the wheel while it can still move", list.ScrollableHeight > 0 && !over.Handled, $"list can move {list.ScrollableHeight} px, page took it {over.Handled}");
        }
        {   // colours: what each theme id means and the colours it gives. DeskBar's and DeskDrawer's self-tests check the very same table, so the three apps look like one.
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
            Theme.Load("custom:200:100:100:100:0:30"); var fe = Theme.Shift(Color.FromRgb(0x10, 0x40, 0xC0), 100, 0); bool warm = Theme.FadeHue == 30 && fe.R > fe.B;   // the fade lands on the picked fade colour (30 = orange), as DeskBar's FadeEnd
            var hard = Theme.Col(0x0A4096); Theme.Load("custom:200:100:100:100:80:30"); var pastel = Theme.Col(0x0A4096); warm &= Theme.Current.Softness == 0.8 && pastel.R + pastel.G + pastel.B > hard.R + hard.G + hard.B;   // softness lifts the backgrounds, as DeskBar
            Theme.Load("custom:200:40"); bool noHue = Theme.FadeHue == -1 && Theme.Current.Softness == 0;
            Check("colours: the fade runs to the fade colour picked in DeskBar", warm && noHue, $"fadeHue {warm}, reset {noHue}, end {fe}");
            Theme.Load("nonsense"); string broken = Theme.Current.Id; Theme.Load("x:40"); string broken2 = Theme.Current.Id; Theme.Load(""); string none = Theme.Current.Id;
            Check("colours: a broken theme name falls back to Blue, as in DeskBar (no theme at all: Dark)", broken == "blue" && broken2 == "blue" && none == "dark", $"{broken} {broken2} {none}");
            Theme.Load(null); var dk = (Theme.Current.Hue, Theme.Current.Sat, Theme.Current.Val, Theme.Grad, Theme.FadeHue, Theme.Col(0x0A4096)); Theme.Load("custom:250:54:100:6:0:223");
            Check("colours: nothing chosen = the Dark colour, with its fade, as DeskBar", dk == (Theme.Current.Hue, Theme.Current.Sat, Theme.Current.Val, Theme.Grad, Theme.FadeHue, Theme.Col(0x0A4096)), dk.ToString());
            Check("colour picker: Light left untouched stays Light, White stays White", Theme.ColourId(0.04, "light", false, 212, 0, 100) == "light" && Theme.ColourId(0.04, null, false, 212, 0, 100) == "white" && Theme.ColourId(0.04, "light", true, 212, 0, 100) == "white", "");
            Check("colour picker: the colour and the fade are rounded as DeskBar rounds them", Theme.ColourId(0.25, null, true, 199.6, 39.5, 100) == "custom:200:40" && Theme.ColourId(0.25, null, true, 200.4, 0.4, 100) == "custom:200:0", Theme.ColourId(0.25, null, true, 199.6, 39.5, 100));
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
        A11y.SelfTest(Check);   // keyboard and screen reader basics (A11y.cs)
        string realLog = Log.File; Log.File = Path.Combine(Path.GetTempPath(), "desktune-selftest-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);

            // a value that didn't exist: applied, then undone = gone again
            var a = new RegOp(RegistryHive.CurrentUser, TestKey, "NewValue", 0);
            Check("reg: not applied at first", !a.IsApplied);
            var before = a.Apply(); Check("reg: applied", a.IsApplied);
            a.Restore(before); Check("reg: undo removes a value that wasn't there", a.Current == null);

            // a value that existed: undone = old value back, same type
            using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.SetValue("Old", 7, RegistryValueKind.DWord);
            var b = new RegOp(RegistryHive.CurrentUser, TestKey, "Old", 0);
            var bb = b.Apply(); Check("reg: overwrites", b.IsApplied);
            b.Restore(bb); Check("reg: undo restores the old value", b.Current is int i && i == 7);

            // binary value (StartupApproved style)
            using (var k = Registry.CurrentUser.CreateSubKey(TestKey + @"\Approved")) k.SetValue("App", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            var s = new StartupOp(RegistryHive.CurrentUser, TestKey + @"\Approved", "App");
            Check("startup: enabled at first", !s.IsApplied);
            var sbk = s.Apply(); Check("startup: disabled", s.IsApplied);
            s.Restore(sbk); Check("startup: undo enables it again", !s.IsApplied);

            // store-app startup task
            using (var k = Registry.CurrentUser.CreateSubKey(TestKey + @"\Task")) k.SetValue("State", 2, RegistryValueKind.DWord);
            var t = new AppStartupOp(TestKey + @"\Task"); var tb = t.Apply(); Check("app startup: off", t.IsApplied); t.Restore(tb); Check("app startup: undo", !t.IsApplied);

            // the log: apply a switch, undo by id, and undo-all after a restart (fresh load from disk)
            var tw = new Tweak { Id = "test", Category = "Test", Title = "Test", Lose = "", Ops = new() { new RegOp(RegistryHive.CurrentUser, TestKey, "L1", 1), new RegOp(RegistryHive.CurrentUser, TestKey, "L2", 1) } };
            Log.Apply(tw); Check("log: applied and recorded", tw.IsApplied && Log.Touched("test"));
            Log.Undo("test"); Check("log: undo by switch", !tw.IsApplied && !Log.Touched("test"));
            Log.Apply(tw); typeof(Log).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
            Log.UndoAll(); Check("log: undo everything after reloading", !tw.IsApplied && Log.Count == 0);

            // one change that can't be put back must not stop the others, and what was put back is saved
            var entriesField = typeof(Log).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            Log.Apply(tw);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Log.File))!.AsArray();
            raw.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = "broken", ["title"] = "Broken", ["when"] = DateTime.Now.ToString("s"), ["steps"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["op"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "nope" }, ["before"] = new System.Text.Json.Nodes.JsonObject() }) });
            File.WriteAllText(Log.File, raw.ToJsonString()); entriesField.SetValue(null, null);
            var failedUndo = Log.UndoAll(); entriesField.SetValue(null, null);
            Check("log: a change that can't be undone doesn't stop the rest", failedUndo.Count == 1 && !tw.IsApplied && !Log.Touched("test") && Log.Count == 1, string.Join("; ", failedUndo));

            // an unreadable log is kept aside, not overwritten with an empty one
            try { File.Delete(Log.File + ".bak"); } catch { }   // no spare copy: an empty list, the broken file kept aside
            File.WriteAllText(Log.File, "[{\"id\":\"cut short"); entriesField.SetValue(null, null);
            bool kept = Log.Count == 0 && Directory.GetFiles(Path.GetDirectoryName(Log.File)!, Path.GetFileName(Log.File) + ".unreadable-*").Length > 0;
            Check("log: an unreadable change log is kept aside", kept);
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(Log.File)!, Path.GetFileName(Log.File) + ".unreadable-*")) try { File.Delete(f); } catch { }
            entriesField.SetValue(null, null);

            // ...and with a spare copy (changes.json.bak, the save before), its changes can still be undone
            File.WriteAllText(Log.File + ".bak", "[{\"id\":\"spare\",\"title\":\"Spare\",\"when\":\"2026-01-01T00:00:00\",\"steps\":[]}]");
            File.WriteAllText(Log.File, new string('\0', 40)); entriesField.SetValue(null, null);
            Check("log: an unreadable change log is replaced by the copy from the save before", Log.Count == 1 && Log.Touched("spare") && Log.Recovered);
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(Log.File)!, Path.GetFileName(Log.File) + ".unreadable-*")) try { File.Delete(f); } catch { }
            try { File.Delete(Log.File + ".bak"); File.Delete(Log.File); } catch { }
            entriesField.SetValue(null, null);

            // sharing already off in Windows' Settings shows as off; a value that is there wins over it, and undo leaves it missing again
            var w = new RegOp(RegistryHive.CurrentUser, TestKey, "Mode", 0) { OffAnyway = () => true };
            bool missing = w.IsApplied;
            using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.SetValue("Mode", 1, RegistryValueKind.DWord);
            bool wins = !w.IsApplied; using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.DeleteValue("Mode");
            var wb = w.Apply(); w.Restore(wb);
            Check("reg: off in Windows counts only while the value is missing", missing && wins && w.Current == null, $"missing {missing}, value wins {wins}");
            Check("sharing: off in Settings counts, sharing on or a policy's own report doesn't", Catalogue.SharingOff(0, 8) && Catalogue.SharingOff(99, 9) && !Catalogue.SharingOff(1, 8) && !Catalogue.SharingOff(3, 99) && !Catalogue.SharingOff(0, 5));

            NineFixes(Check, entriesField);
            ServiceUndo(Check);   // services: only with administrator rights (the GitHub check has them)
            TurnedBackOn(Check, entriesField);
            StarterRules(Check);
            TaskUndo(Check, entriesField);
            SignInCheck(Check);

            Check("command parsing", Catalogue.ExeOf("\"C:\\Program Files\\App\\app.exe\" --min") == @"C:\Program Files\App\app.exe" && Catalogue.ExeOf(@"C:\x\tool.exe /s") == @"C:\x\tool.exe");
            Check("store app names", Catalogue.FriendlyPackage("SpotifyAB.SpotifyMusic_zpdnekdrzrea0") == "SpotifyMusic" && Catalogue.FriendlyPackage("MicrosoftTeams_8wekyb3d8bbwe") == "MicrosoftTeams");

            var cat = Catalogue.Build(); var cats = cat.Select(x => x.Category).Distinct().ToList();
            Check("catalogue builds", cat.Count > 5, $"({cat.Count} switches: {string.Join(", ", cats)}; already off: {cat.Count(x => x.IsApplied)})");
            Check("every switch has a unique id", cat.Select(x => x.Id).Distinct().Count() == cat.Count);
            var share = cat.First(x => x.Id == "share-updates");
            Check("sharing switch: writes the download-mode policy, needs administrator rights", share.Admin && share.Ops[0].Describe() == @"HKLM\Software\Policies\Microsoft\Windows\DeliveryOptimization\DODownloadMode = 0", $"(this PC: already off {share.IsApplied})");
            var starters = cat.Where(x => x.Starter).ToList();
            Check("starters: none is in a preset, all need administrator rights", starters.All(x => x.Preset.Length == 0 && x.Admin), $"({starters.Count} listed)");
        }
        catch (Exception ex) { Check("no exception", false, ex.ToString()); }
        finally { Registry.CurrentUser.DeleteSubKeyTree(TestKey, false); try { File.Delete(Log.File); } catch { } Log.File = realLog; }
        StartupNews(Check);
        foreach (var (n, ok, d) in LaunchCheck.Checks("desktune", 2)) Check(n, ok, d);   // the Settings button's way to the Desk settings window (LaunchCheck.cs)
        foreach (var (n, ok, d) in SingleInstance.Checks()) Check(n, ok, d);   // one DeskTune window (SingleInstance.cs)
        foreach (var (n, ok, d) in Cleanup.Checks(Path.GetDirectoryName(Path.GetFullPath(reportFile))!)) Check(n, ok, d);   // Free up disk space (Cleanup.cs): only on files it makes itself
        sb.AppendLine($"{fail} failure(s)");
        File.WriteAllText(reportFile, sb.ToString());
        return fail;
    }

    /// Closing halfway, apps that don't come back, half-applied switches, printers, policies, launchers, other accounts and restore points.
    private static void NineFixes(Action<string, bool, string> check, System.Reflection.FieldInfo entries)
    {
        var real = AppxOp.PowerShell; const string app = "DeskTune.SelfTest.App";
        bool onDisk = false, there = true, comesBack = false; int removeCode = 0;
        string Saved() => File.Exists(Log.File) ? File.ReadAllText(Log.File) : "";
        AppxOp.PowerShell = script =>   // a pretend PowerShell: nothing is removed or installed
        {
            if (script.Contains("Remove-AppxPackage")) { onDisk = Saved().Contains(app); if (removeCode == 0) there = false; return removeCode; }
            if (script.Contains("SilentlyContinue")) { if (comesBack) there = true; return there ? 0 : 1; }
            return there ? 1 : 0;
        };
        try
        {
            File.Delete(Log.File); entries.SetValue(null, null); AppxOp.StorePages.Clear(); AppxOp.Installed.Add(app);
            var tw = new Tweak { Id = "appx", Category = "Test", Title = "Appx", Lose = "", Ops = new() { new AppxOp(app) } };
            removeCode = 1; bool threw = Throws(() => Log.Apply(tw)); check("log: a change Windows refused leaves no undo entry", threw && Log.Count == 0 && !Saved().Contains(app), "");
            removeCode = 0; Log.Apply(tw); check("log: the undo record is on disk before the change is made", onDisk && Log.Count == 1, $"on disk {onDisk}");
            var missing = Log.UndoAll();
            check("apps: one that isn't back stays in the undo log, its Store page is offered", missing.Count == 1 && Log.Count == 1 && AppxOp.StorePages.Count == 1, string.Join("; ", missing));
            comesBack = true; var back = Log.UndoAll(); check("apps: marked restored once it is really back", back.Count == 0 && Log.Count == 0 && AppxOp.Installed.Contains(app), "");
            AppxOp.StorePages.Clear(); there = false; comesBack = false;
            check("apps: a retired one gets no Store page", Throws(() => new AppxOp("Microsoft.SkypeApp").Restore(new System.Text.Json.Nodes.JsonObject { ["family"] = "x_y" })) && AppxOp.StorePages.Count == 0, "");
            {   // the Widgets switch removes an app: undone from the log it must ask Windows to bring back that very package, and offer the Store when it can't
                var scripts = new List<string>(); bool here = true, returns = true;
                AppxOp.PowerShell = s => { scripts.Add(s); if (s.Contains("Remove-AppxPackage")) { here = false; return 0; } if (returns) here = true; return here ? 0 : 1; };
                var wop = new AppxOp(Catalogue.WidgetsApp) { Family = Catalogue.WidgetsApp + "_cw5n1h2txyewy", Have = () => here };
                var wt = new Tweak { Id = "widgets", Category = "Test", Title = "Remove Widgets", Lose = "", Ops = new() { wop } };
                File.Delete(Log.File); entries.SetValue(null, null); AppxOp.StorePages.Clear();
                Log.Apply(wt); bool removed = wt.IsApplied && Log.Touched("widgets");
                var left = Log.UndoAll();
                check("widgets: removed and then put back by family name, no Store needed", removed && left.Count == 0 && here && !wt.IsApplied && scripts.Any(s => s.Contains("-RegisterByFamilyName -MainPackage '" + wop.Family + "'")), string.Join("; ", left));
                Log.Apply(wt); returns = false; left = Log.UndoAll();
                check("widgets: if Windows can't bring it back, the Store page for it is offered and it stays undoable", left.Count == 1 && Log.Touched("widgets") && AppxOp.StorePages.SequenceEqual(new[] { "ms-windows-store://pdp/?PFN=" + wop.Family }), string.Join("; ", left));
                File.Delete(Log.File); entries.SetValue(null, null); AppxOp.StorePages.Clear();
            }
            check("a refused change is said in plain words", Log.Why(new UnauthorizedAccessException("Attempted to perform an unauthorized operation.")) == "Windows protects this setting and didn't allow the change" && Log.Why(new InvalidOperationException("No.")) == "No", "");
            check("apps: a made-up name from the log never reaches PowerShell", Throws(() => new AppxOp("a'; calc; '").Restore(new System.Text.Json.Nodes.JsonObject())), "");
        }
        finally { AppxOp.PowerShell = real; AppxOp.StorePages.Clear(); AppxOp.Installed.Remove(app); }

        // one step that can't be put back doesn't leave the others changed, and they aren't put back a second time
        File.Delete(Log.File); entries.SetValue(null, null);
        using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.SetValue("Half", 1, RegistryValueKind.DWord);
        File.WriteAllText(Log.File, "[{\"id\":\"half\",\"title\":\"Half\",\"steps\":[{\"op\":{\"type\":\"reg\",\"hive\":\"CurrentUser\",\"key\":\"Software\\\\DeskTuneSelfTest\",\"name\":\"Half\"},\"before\":{\"exists\":false}},{\"op\":{\"type\":\"nope\"},\"before\":{}}]}]");
        var half = new RegOp(RegistryHive.CurrentUser, TestKey, "Half", 1);
        var f1 = Log.UndoAll(); bool first = f1.Count == 1 && half.Current == null && Log.Touched("half");
        using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.SetValue("Half", 5, RegistryValueKind.DWord);
        Log.UndoAll(); check("log: every step is tried, and a restored one is left alone afterwards", first && half.Current is int v && v == 5, string.Join("; ", f1));
        File.Delete(Log.File); entries.SetValue(null, null);

        check("policy keys need administrator rights in the user's part too", new RegOp(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "x", 1).Admin && !new RegOp(RegistryHive.CurrentUser, TestKey, "x", 1).Admin, "");
        var states = new List<bool>();
        for (int s = 0; s <= 4; s++) { using (var k = Registry.CurrentUser.CreateSubKey(TestKey + @"\State")) k.SetValue("State", s, RegistryValueKind.DWord); states.Add(new AppStartupOp(TestKey + @"\State").IsApplied); }
        check("app startup: never on, off by you and off by policy all count as off", states.SequenceEqual(new[] { true, true, false, true, false }), string.Join(",", states));
        string[] virtualOnly = { "Microsoft Print to PDF", "OneNote (Desktop)", "Fax" };
        check("printing: a network printer you connected to counts", !Catalogue.HasRealPrinter(virtualOnly, Array.Empty<string>()) && Catalogue.HasRealPrinter(virtualOnly, new[] { ",,server,printer" }) && Catalogue.HasRealPrinter(new[] { "HP OfficeJet" }, Array.Empty<string>()), "");
        check("startup memory: the program, not its launcher",
            Catalogue.ProcessOf("\"C:\\x\\Discord\\Update.exe\" --processStart Discord.exe") == "Discord.exe" && Catalogue.ProcessOf("\"C:\\x\\Update.exe\" --processStart \"My App.exe\"") == "My App.exe"
            && Catalogue.ProcessOf("rundll32.exe C:\\x\\a.dll,Run") == "" && Catalogue.ProcessOf("rundll32 a.dll,Run") == "" && Catalogue.ProcessOf("\"C:\\x\\Spotify.exe\" --autostart") == @"C:\x\Spotify.exe", "");
        check("administrator: only offered when it keeps your account", Elevation.MayElevate(false, 3) && Elevation.MayElevate(true, 1) && !Elevation.MayElevate(false, 1) && !Elevation.OtherAccount, $"this account can: {Elevation.CanElevate}, signed-in account seen: {Elevation.SignedInUser() != null}");
        check("restore point: only claimed when a new one appeared", Elevation.PointMessage(7, 8) == "Restore point made." && Elevation.PointMessage(7, 7).StartsWith("No new") && Elevation.PointMessage(null, 7).StartsWith("Asked"), "");
    }

    /// A throw-away service, set to "Automatic (delayed start)", is switched off and put back the way the Services switches do it: it must come back delayed,
    /// and putting back a service that no longer exists is not an error.
    private static void ServiceUndo(Action<string, bool, string> check)
    {
        const string name = "DeskTuneSelfTest";
        var op = new ServiceOp(name);
        if (!Elevation.IsAdmin) return;   // creating a test service needs administrator rights
        Op.Run("sc.exe", $"delete {name}");
        try
        {
            int made = Op.Run("sc.exe", $"create {name} binPath= \"%SystemRoot%\\System32\\svchost.exe -k DeskTuneSelfTestNoSuchGroup\" start= delayed-auto");
            if (made != 0 || !op.Exists) { check("service: test service created", false, $"(sc.exe answered {made})"); return; }
            var before = op.Apply();
            check("service: switched off", op.IsApplied && (int?)before["delayed"] == 1, before.ToJsonString());
            var sw = System.Diagnostics.Stopwatch.StartNew(); op.Restore(before);
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            check("service: undo brings back Automatic (delayed start)", !op.IsApplied && k?.GetValue("Start") is 2 && k.GetValue("DelayedAutostart") is 1, $"({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex) { check("service: no exception", false, ex.ToString()); }
        finally { Op.Run("sc.exe", $"stop {name}", 10000); Op.Run("sc.exe", $"delete {name}"); }
        bool gone = !Throws(() => op.Restore(new System.Text.Json.Nodes.JsonObject { ["start"] = 2, ["delayed"] = 1 }));
        check("service: putting back a service that no longer exists is not an error", gone, "");
    }

    /// What you switched off and is on again is noticed, can be switched off again, and undoing that still ends where you started.
    private static void TurnedBackOn(Action<string, bool, string> check, System.Reflection.FieldInfo entries)
    {
        File.Delete(Log.File); entries.SetValue(null, null);
        using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) { k.SetValue("Back1", 5, RegistryValueKind.DWord); k.DeleteValue("Back2", false); }
        var one = new RegOp(RegistryHive.CurrentUser, TestKey, "Back1", 0); var two = new RegOp(RegistryHive.CurrentUser, TestKey, "Back2", 0);
        var tw = new Tweak { Id = "back", Category = "Test", Title = "Back", Lose = "", Ops = new() { one, two } };
        bool never = !Log.Reverted(tw); Log.Apply(tw); bool held = !Log.Reverted(tw);
        using (var k = Registry.CurrentUser.CreateSubKey(TestKey)) k.SetValue("Back1", 1, RegistryValueKind.DWord);   // "Windows" turns it back on
        entries.SetValue(null, null); bool seen = Log.Reverted(tw);
        Log.Apply(tw); bool again = tw.IsApplied && !Log.Reverted(tw) && Log.Count == 1;
        Log.Undo("back"); bool undone = one.Current is int v && v == 5 && two.Current == null && Log.Count == 0 && !Log.Reverted(tw);
        check("turned back on: noticed, switched off again, and undo ends at the very first values", never && held && seen && again && undone, $"never {never}, held {held}, seen {seen}, again {again}, undone {undone}");

        // a step that never happened is not "turned back on"
        var first = new Tweak { Id = "part", Category = "Test", Title = "Part", Lose = "", Ops = new() { one } };
        Log.Apply(first);
        var both = new Tweak { Id = "part", Category = "Test", Title = "Part", Lose = "", Ops = new() { one, two } };
        check("turned back on: a half-applied switch isn't reported as turned back", !Log.Reverted(both), "");
        Log.Undo("part"); File.Delete(Log.File); entries.SetValue(null, null);
    }

    /// What the background starters list leaves out, and how it names things. No real service or task is touched.
    private static void StarterRules(Action<string, bool, string> check)
    {
        var sec = new List<(string, string)> { (@"D:\Guard\Shield", "Acme Shield Ltd") };
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        bool Out(string exe, string maker, string name = "x") => Catalogue.LeaveOut(exe, maker, name, sec);
        var wrong = new List<string>();
        void Want(bool ok, string what) { if (!ok) wrong.Add(what); }
        Want(Out(Path.Combine(win, @"System32\svchost.exe"), ""), "Windows");
        Want(Out(Path.Combine(win, @"System32\DriverStore\a\b.exe"), "Intel Corporation"), "driver");
        Want(Out(@"C:\Program Files\Samsung\USB Drivers\27_ssconn\conn\ss_conn_service.exe", "DEVGURU Co., LTD"), "a driver's helper outside Windows");
        Want(Out(@"C:\Program Files\Common Files\x\OfficeClickToRun.exe", "Microsoft Corporation"), "Microsoft");
        Want(Out(@"C:\Program Files\Microsoft GameInput\x64\GameInputRedistService.exe", ""), "Microsoft folder");
        Want(Out(@"C:\Program Files (x86)\Panda Security\x\UnifiedSDK.Service.exe", "AnchorFree Inc."), "Panda by folder");
        Want(Out(@"D:\Guard\Shield\svc.exe", ""), "registered product's folder");
        Want(Out(@"D:\Else\svc.exe", "Acme Shield Ltd"), "registered product's maker");
        Want(Out(@"D:\Else\svc.exe", "", "Example Antivirus Service"), "antivirus by name");
        Want(Out(Path.Combine(local, @"Programs\DeskDrawer\DeskDrawer.exe"), ""), "Desk app");
        Want(Out("tool.exe", "") && Out("", ""), "unknown program");
        Want(!Out(@"C:\Program Files\Tailscale\tailscaled.exe", "Tailscale Inc.", "Tailscale"), "an ordinary service");
        Want(!Out(@"C:\Tools\reset.exe", "", "Preset Reset helper"), "'eset' inside a word");
        check("starters: Windows, drivers, Microsoft, security software and Desk apps are left out", wrong.Count == 0, string.Join(", ", wrong));

        check("starters: the program in a command line",
            Catalogue.ProgramPath("\"C:\\A B\\x.exe\" --run") == @"C:\A B\x.exe" && Catalogue.ProgramPath(@"C:\A B\x.exe -k y") == @"C:\A B\x.exe" && Catalogue.ProgramPath(@"\??\C:\x\y.exe") == @"C:\x\y.exe"
            && Catalogue.ProgramPath(@"%windir%\System32\a.exe") == Path.Combine(win, @"System32\a.exe") && Catalogue.ProgramPath(@"system32\drivers\a.sys") == "" && Catalogue.ProgramPath("powershell.exe -x") == "", "");
        check("starters: versions don't make a new switch",
            Catalogue.Unversioned(@"\GoogleUser\GoogleUpdaterTaskUser160.0.8193.0{54EBEE71-69FC-4FC2-AE90-7024C86DAE8A}") == @"\GoogleUser\GoogleUpdaterTaskUser"
            && Catalogue.Unversioned("GoogleUpdaterService160.0.8193.0") == "GoogleUpdaterService" && Catalogue.Unversioned("Razer Game Manager Service 3") == "Razer Game Manager Service 3", "");
        check("starters: a task named only by a GUID keeps its name, so two of them aren't one switch",
            new[] { @"\{825cc218-5f92-486d-8d59-c4f23fcf1f32}", @"\Vendor\{825cc218-5f92-486d-8d59-c4f23fcf1f32}", "{825cc218-5f92-486d-8d59-c4f23fcf1f32}" }.All(n => Catalogue.Unversioned(n) == n), "");
        check("starters: sign-in and start-up tasks count, timed ones only for updaters, on-request never",
            Catalogue.StartsByItself(new[] { 9 }, "a", "a.exe") && Catalogue.StartsByItself(new[] { 8 }, "a", "a.exe") && !Catalogue.StartsByItself(new[] { 2 }, "a", "a.exe")
            && Catalogue.StartsByItself(new[] { 2 }, "Foo Update", "a.exe") && !Catalogue.StartsByItself(Array.Empty<int>(), "Foo Update", "a.exe"), "");
        check("starters: something unknown is called unknown", Catalogue.WhatYouLose("x", "", @"C:\x\y.exe").StartsWith("DeskTune doesn't know"), "");
    }

    /// A throw-away sign-in task of your own, switched off and put back the way the starters switches do it.
    private static void TaskUndo(Action<string, bool, string> check, System.Reflection.FieldInfo entries)
    {
        const string name = "DeskTuneSelfTest";
        File.Delete(Log.File); entries.SetValue(null, null);
        dynamic? root = null;
        try
        {
            root = TaskOp.Scheduler().GetFolder("\\");
            string me = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string xml = $"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger><UserId>{System.Security.SecurityElement.Escape(me)}</UserId></LogonTrigger></Triggers>"
                + "<Actions><Exec><Command>C:\\DeskTuneSelfTest\\none.exe</Command></Exec></Actions></Task>";
            root.RegisterTask(name, xml, 6 /*create or update*/, null, null, 3 /*only while signed in*/);
            var op = new TaskOp("\\" + name);
            var tw = new Tweak { Id = "task:test", Category = "Test", Title = "Task", Lose = "", Ops = new() { op }, Starter = true };
            bool on = !op.IsApplied; Log.Apply(tw); bool off = (bool)root.GetTask(name).Enabled == false && op.IsApplied;
            root.GetTask(name).Enabled = true;   // the app's updater switches itself back on
            var seen = new Tweak { Id = "task:test", Category = "Test", Title = "Task", Lose = "", Ops = new() { new TaskOp("\\" + name) }, Starter = true };
            bool back = Log.Reverted(seen); Log.Apply(seen);
            entries.SetValue(null, null); Log.Undo("task:test"); bool restored = (bool)root.GetTask(name).Enabled && Log.Count == 0;
            check("task: switched off, noticed when back on, and undone from the saved log", on && off && back && restored, $"on {on}, off {off}, back {back}, restored {restored}");
            root.DeleteTask(name, 0);
            bool gone = Throws(() => new TaskOp("\\" + name).Restore(new System.Text.Json.Nodes.JsonObject { ["enabled"] = true }));
            check("task: one that is gone is only forgotten with administrator rights", gone != Elevation.IsAdmin, $"threw {gone}");
        }
        catch (Exception ex) { check("task: no exception", false, ex.Message); }
        finally { try { root?.DeleteTask(name, 0); } catch { } File.Delete(Log.File); entries.SetValue(null, null); }
    }

    /// The sign-in check's switch, on the test key: off until turned on, and nothing left behind when turned off.
    private static void SignInCheck(Action<string, bool, string> check)
    {
        string real = Watch.RunKey; Watch.RunKey = TestKey + @"\Run";
        try
        {
            bool off = !Watch.Enabled; Watch.Enabled = true; bool on = Watch.Enabled;
            using var k = Registry.CurrentUser.OpenSubKey(Watch.RunKey);
            string cmd = k?.GetValue(Watch.RunName) as string ?? "";
            Watch.Enabled = false; bool gone = !Watch.Enabled;
            check("sign-in check: off by default, on runs DeskTune --check, off removes it", off && on && gone && cmd == $"\"{App.InstalledExe}\" --check", cmd);
        }
        finally { Watch.RunKey = real; }
        check("sign-in check: the note names what is back on", Watch.Summary(new[] { "A" }).Contains("switched it off") && Watch.Summary(new[] { "A", "B", "C", "D" }).EndsWith("and 1 more."), "");
    }

    /// "Warn when an app adds itself to startup" and what each one used at sign-in (NewStartup.cs, SignInCost.cs).
    private static void StartupNews(Action<string, bool, string> check)
    {
        string log = Log.File, dir = Path.Combine(Path.GetTempPath(), "desktune-startup-test"); Directory.CreateDirectory(dir);
        Log.File = Path.Combine(dir, "changes.json");
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", made = "DeskTune made-up test entry";
        try
        {
            Tweak Fake(string id, string exe = "GoogleDriveFS") => new() { Id = id, Category = "Starts with Windows", Title = "Don't start X with Windows", Lose = "", Ops = new() { new RegOp(RegistryHive.CurrentUser, TestKey, "none", 1) }, Processes = new[] { exe } };
            File.Delete(NewStartup.File);
            NewStartup.Remember(new[] { Fake("startup:a:Updater160.0.1") });
            var news = NewStartup.Find(new[] { Fake("startup:a:Updater161.2.9"), Fake("startup:a:Other"), Fake("startup:a:Bar", "DeskBar") }, NewStartup.Read());
            check("new startup: only an entry that wasn't there is news (not a new version number, not a Desk app)", news.Count == 1 && news[0].Id == "startup:a:Other" && NewStartup.Name(news[0]) == "X", $"{news.Count}");
            const string xml = "<StartupData><Process Name=\"C:\\a\\GoogleDriveFS.exe\"><DiskUsage Units=\"bytes\">1048576</DiskUsage><CpuUsage Units=\"us\">1500000</CpuUsage></Process>"
                + "<Process Name=\"C:\\a\\GoogleDriveFS.exe\"><DiskUsage Units=\"bytes\">1048576</DiskUsage><CpuUsage Units=\"us\">500000</CpuUsage></Process>"
                + "<Process Name=\"C:\\a\\odd.exe\"><CpuUsage Units=\"ms\">5</CpuUsage></Process></StartupData>";
            var m = SignInCost.Parse(xml, new DateTime(2026, 7, 8));
            check("sign-in cost: processes of one program are added up", m.Apps["googledrivefs"] is { Cpu: 2.0, Disk: 2097152 }, "");
            check("sign-in cost: an unknown unit is no data, not a guess", !m.Apps.ContainsKey("odd") && SignInCost.Line(m, new Tweak { Id = "x", Category = "", Title = "", Lose = "", Ops = new(), Processes = new[] { "odd" } }) == "At sign-in: no data.", "");
            check("sign-in cost: the line shows what was measured, old numbers with their date", SignInCost.Line(m with { When = DateTime.Now }, Fake("y")) == $"At sign-in: {2.0:N1} s of processor time and {2.0:N1} MB of disk."
                && SignInCost.Line(m, Fake("y")) == $"At sign-in on {m.When:d MMM yyyy}: {2.0:N1} s of processor time and {2.0:N1} MB of disk.", SignInCost.Line(m, Fake("y")));
            SignInHelpers(check, Fake);
            File.WriteAllText(Path.Combine(dir, "S-1_StartupInfo1.xml"), xml, System.Text.Encoding.Unicode); File.WriteAllText(Path.Combine(dir, "S-1_StartupInfo2.xml"), "<broken", System.Text.Encoding.Unicode);
            check("sign-in cost: a broken newest file falls back to the one before", SignInCost.FromWindows(dir, "S-1")?.Apps.Count == 1, "");
            var real = SignInCost.Latest();
            check("sign-in cost: reading this PC's files never fails", true, real == null ? "none" : $"{(real.ByWindows ? "Windows" : "DeskTune")} {real.When:d MMM yyyy}, {real.Apps.Count} programs");
        }
        finally
        {
            Log.File = log; try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void SignInHelpers(Action<string, bool, string> check, Func<string, string, Tweak> fake)
    {
        static SignInCost.Proc P(int id, int parent, string path, double cpu, double start = 0) => new(id, parent, start == 0 ? id : start, Path.GetFileNameWithoutExtension(path), path, cpu, null);
        const string store = @"C:\Program Files\WindowsApps\MSTeams_26151.1.0_x64__8wekyb3d8bbwe\ms-teams.exe";
        var starts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OneDrive", "Bar", "MSTeams_8wekyb3d8bbwe" };
        var u = SignInCost.Total(new[]
        {
            P(1, 0, @"C:\od\OneDrive.exe", 1), P(2, 1, @"C:\edge\msedgewebview2.exe", 2), P(3, 2, @"C:\edge\msedgewebview2.exe", 4), P(4, 1, @"C:\od\26.1\helper.exe", 8),
            P(5, 1, @"C:\chrome\chrome.exe", 16), P(6, 1, @"C:\bar\Bar.exe", 32), P(7, 0, store, 64), P(8, 7, @"C:\edge\msedgewebview2.exe", 128),
            P(20, 21, @"C:\edge\msedgewebview2.exe", 256, 1), P(21, 0, @"C:\od\OneDrive.exe", 0, 5),   // the parent's number, reused later
        }, starts);
        check("sign-in cost: an app's helpers count as its own, other programs it opens don't", u["OneDrive"].Cpu == 15 && u["chrome"].Cpu == 16 && u["Bar"].Cpu == 32 && u["msedgewebview2"].Cpu == 256, string.Join(", ", u.Select(a => $"{a.Key} {a.Value.Cpu}")));
        var teams = new Tweak { Id = "appstartup:MSTeams_8wekyb3d8bbwe:TeamsTfwStartupTask", Category = "Starts with Windows", Title = "", Lose = "", Ops = new() };
        check("sign-in cost: a Store app is matched by its package", u["MSTeams_8wekyb3d8bbwe"].Cpu == 192 && SignInCost.Line(new(DateTime.Now, false, u), teams).Contains($"{192.0:N1} s"), SignInCost.Line(new(DateTime.Now, false, u), teams));
        var day = new DateTime(2026, 7, 8, 9, 0, 0);
        SignInCost.Measured At(DateTime when, bool win) => new(when, win, new());
        check("sign-in cost: the same sign-in keeps Windows' numbers, a later one DeskTune's", SignInCost.Pick(At(day, true), At(day.AddMinutes(2), false))!.ByWindows
            && !SignInCost.Pick(At(day, true), At(day.AddDays(1), false))!.ByWindows && !SignInCost.Pick(null, At(day, false))!.ByWindows && SignInCost.Pick(At(day, true), null)!.ByWindows, "");
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var self = new[] { fake("startup:a:self", me.ProcessName) }; string saved = Path.Combine(Path.GetDirectoryName(Log.File)!, "signin-cost.json"); File.Delete(saved);
        SignInCost.Record(self, me.StartTime, me.StartTime.AddHours(1));
        bool late = !File.Exists(saved);
        SignInCost.Record(self, me.StartTime, me.StartTime.AddMinutes(2));
        check("sign-in cost: measured soon after sign-in, never long after", late && File.Exists(saved) && File.ReadAllText(saved).Contains(me.ProcessName), $"{late} {File.Exists(saved)}");
        File.Delete(saved); Directory.CreateDirectory(saved);
        check("sign-in cost: a file that can't be written is no crash", !Throws(() => SignInCost.Record(self, me.StartTime, me.StartTime.AddMinutes(2))), "");
        Directory.Delete(saved);
    }

    private static bool Throws(Action a) { try { a(); return false; } catch { return true; } }

    /// --snapshot file.png: renders the window once the scan has had time to finish, then exits.
    public static void SnapshotLater(Window w, string file)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var root = (FrameworkElement)w.Content; var dpi = VisualTreeHelper.GetDpi(root);
            var rtb = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var bg = new DrawingVisual(); using (var dc = bg.RenderOpen()) dc.DrawRectangle((Brush)w.FindResource("WinBg"), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            rtb.Render(bg); rtb.Render(root);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb)); using (var fs = File.Create(file)) enc.Save(fs);
            Application.Current.Shutdown();
        };
        t.Start();
    }
}
