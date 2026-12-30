using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// The switches the Desk settings window (DeskBar) sends, and a phone's tile. Saves nothing, AutoPlay on keys of its own, no real watcher started.
    static void SharedSettingsTest(Action<string, bool, string> check)
    {
        const string key = @"Software\DeskDrawerSelfTest\shared", dev = "WpdDeviceHandler_{test}", explorer = "MSWPDShellNamespaceHandler";
        bool noSave = Settings.NoSave, resident = App.Resident; Settings.NoSave = true;
        var s = Settings.Load(); var was = (s.OpenPhone, s.KeepReady, s.TickBoxes, s.CloudMarks);
        var start = Settings.StartWatcher; int started = 0; Settings.StartWatcher = () => started++;
        string pipe = Instance.PipeName; Instance.PipeName = pipe + "-shared" + Environment.ProcessId;
        var cu = Registry.CurrentUser; PhoneAutoPlay.Root = key;
        string? Choice() { using var k = cu.OpenSubKey($@"{key}\UserChosenExecuteHandlers\{dev}"); return k?.GetValue("") as string; }
        var removable = CardSlots.IsRemovable; CardSlots.IsRemovable = _ => false;   // a slot answering late re-reads the real drives over the pretend list
        MainWindow? w = null;
        try
        {
            cu.CreateSubKey($@"{key}\KnownDevices\{dev}").Dispose(); using (var k = cu.CreateSubKey($@"{key}\UserChosenExecuteHandlers\{dev}")) k.SetValue("", explorer);
            s.KeepReady = true; s.OpenPhone = false; s.TickBoxes = false; s.CloudMarks = true;
            Settings.ApplyOffline(new[] { "OpenPhone=1", "TickBoxes=1", "CloudMarks=0" });
            check("closed: the three switches are taken, the kept-ready copy is started", s.OpenPhone && s.TickBoxes && !s.CloudMarks && started == 1, $"started {started}");
            PhoneAutoPlay.Set(true);   // what that copy does as it starts
            check("phone switch on: Windows takes no action for a known phone", Choice() == "MSTakeNoAction", $"{Choice()}");
            Settings.ApplyOffline(new[] { "OpenPhone=0" });
            check("closed, switched off: Windows gets its choice back, nothing started", !s.OpenPhone && Choice() == explorer && started == 1, $"{Choice()}");
            s.KeepReady = false; Settings.ApplyOffline(new[] { "OpenPhone=1" });
            check("Keep ready off: no copy started", started == 1, $"started {started}");

            App.Resident = true; s.KeepReady = true; s.OpenPhone = false; s.TickBoxes = false; s.CloudMarks = true;
            Theme.Load(s.Theme); Theme.Apply();
            w = new MainWindow { Left = -32000, Top = 0, Width = 1100, Height = 700, ShowInTaskbar = false, ShowActivated = false, WindowState = WindowState.Normal };
            w.Show(); Pump(800);
            w.ApplySetting("OpenPhone=1"); check("running: phone switch on starts watching", s.OpenPhone && w.WatchesPhones, "");
            w.ApplySetting("OpenPhone=0"); check("running: phone switch off stops watching", !s.OpenPhone && !w.WatchesPhones, "");
            w.ApplySetting("TickBoxes=1"); w.ApplySetting("TickBoxes=1"); check("running: tick boxes set, not flipped", s.TickBoxes, "");
            w.ApplySetting("CloudMarks=0"); w.ApplySetting("CloudMarks=0"); check("running: OneDrive marks set, not flipped", !s.CloudMarks, "");
            w.PhoneTileTest(check, Environment.GetEnvironmentVariable("DD_SHOTS"));
        }
        catch (Exception ex) { check("shared settings: no exception", false, ex.ToString()); }
        finally
        {
            App.Resident = false;
            try { w?.Close(); } catch { }
            App.Resident = resident; Instance.PipeName = pipe; Settings.StartWatcher = start; PhoneAutoPlay.Root = PhoneAutoPlay.Real;
            CardSlots.IsRemovable = removable;
            (s.OpenPhone, s.KeepReady, s.TickBoxes, s.CloudMarks) = was; Settings.NoSave = noSave;
            try { cu.DeleteSubKeyTree(key, false); } catch { }
        }
    }
}

public partial class MainWindow
{
    internal void PhoneTileTest(Action<string, bool, string> check, string? shots)
    {
        static IEnumerable<object> All(object o) { yield return o; if (o is DependencyObject d) foreach (var c in LogicalTreeHelper.GetChildren(d)) foreach (var x in All(c)) yield return x; }
        TextBlock? Text(Func<string, bool> f) => All(HomeContent).OfType<TextBlock>().FirstOrDefault(t => f(t.Text));
        TapBorder? Tile() => All(HomeContent).OfType<TapBorder>().FirstOrDefault(t => All(t).OfType<TextBlock>().Any(x => x.Text == "Test phone"));
        void Shot(string name)
        {
            if (shots == null) return;
            var e = (FrameworkElement)Content; e.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)e.ActualWidth, (int)e.ActualHeight, 96, 96, PixelFormats.Pbgra32); bmp.Render(e);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp)); using var f = File.Create(Path.Combine(shots, name + ".png")); png.Save(f);
        }
        var cache = _drivesCache; var read = PhoneSpace;
        _drivesBusy = 1;   // no real re-read over the pretend list
        try
        {
            _drivesCache = new() { (@"C:\", "Local Disk (C:)", 100L << 30, 500L << 30), (Mtp.Tag + "Test phone", "Test phone", 0, 0) };
            var gate = new ManualResetEventSlim(); bool answered = false;   // the pretend phone answers only when let
            _phoneSpace.Clear(); PhoneSpace = _ => { answered = gate.Wait(10000); return (64L << 30, 256L << 30); };
            Navigate(ThisPcTag); SelfTest.Pump(300);
            check("tile: drawn without waiting for the phone", !answered && Text(t => t == "Phone") != null, "");
            var size = Tile()!.RenderSize; var at = Tile()!.TranslatePoint(new Point(), HomeContent); Shot("phone-before");
            gate.Set(); SelfTest.Pump(1200);
            check("tile: free space arrives", Text(t => t.Contains("free of 256")) != null, "");
            check("tile: nothing moves when it does", Tile()!.RenderSize == size && Tile()!.TranslatePoint(new Point(), HomeContent) == at, $"{size} -> {Tile()!.RenderSize}");
            Shot("phone-after");
            PhoneSpace = _ => (0, 0); ShowHome(); SelfTest.Pump(600);
            check("tile: a locked phone shows no numbers", Text(t => t.Contains("free of 256")) == null && Text(t => t == "Phone") != null && Tile()!.RenderSize == size, ""); Shot("phone-locked");
            _phoneSpace.Clear(); PhoneSpace = _ => (64L << 30, 256L << 30); Navigate(HomeTag); SelfTest.Pump(3000); Shot("home-phone");
            check("home: the phone's card shows its space", Text(t => t.Contains("free of 256")) != null, "");

            PhoneSpace = Mtp.Space;   // the real phone, if one is plugged in: read only
            _phoneSpace.Clear();
            foreach (var d in Mtp.Devices()) { var r = Mtp.Space(d); check($"real phone read: {d}", true, $"free {r.Free} of {r.Total}"); }
            _drivesCache = ReadDrives(); Navigate(ThisPcTag); SelfTest.Pump(4000); Shot("this-pc-real");
        }
        finally { _drivesCache = cache; PhoneSpace = read; _phoneSpace.Clear(); _drivesBusy = 0; }
    }
}
