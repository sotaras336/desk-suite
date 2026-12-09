using System.IO;
using System.Text;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// DeskDrawer.exe --phonetest report.txt : with a phone plugged in (unlocked, File transfer), copies a throw-away folder of awkward files to its Download folder,
    /// reads it back through the phone browser, copies it back to the PC and compares, then deletes it from the phone. Prints PASS/FAIL lines.
    public static int PhoneTest(string reportFile)
    {
        var sb = new StringBuilder(); int fail = 0;
        void Check(string name, bool ok, string extra = "") { sb.AppendLine((ok ? "PASS " : "FAIL ") + name + (extra.Length > 0 ? "  " + extra : "")); if (!ok) fail++; }
        string tmp = Path.Combine(Path.GetTempPath(), "dd-phone-" + Guid.NewGuid().ToString("N")[..6]), name = "DeskDrawerTest-" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            var devs = Mtp.Devices(); Check("a phone is listed", devs.Count > 0, string.Join(", ", devs));
            if (devs.Count == 0) return Finish();
            string phone = Mtp.Tag + devs[0], dl = phone + "\\Internal storage\\Download";
            Check("its Download folder can be read", Mtp.Read(dl).Count > 0);
            string src = Path.Combine(tmp, name); Directory.CreateDirectory(src);
            var expect = new Dictionary<string, long>();
            void Make(string rel, int bytes) { string p = Path.Combine(src, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); var b = new byte[bytes]; new Random(bytes).NextBytes(b); File.WriteAllBytes(p, b); expect[rel.Replace('\\', '/')] = bytes; }
            Make("empty.txt", 0); Make("noext", 10); Make("app.exe", 2); Make("a.apk", 3); Make("sp ace & ünï (1).txt", 5); Make("big.bin", 60_000_000); Make("sub\\deep\\in.txt", 7);
            for (int i = 1; i <= 300; i++) Make($"many\\f{i}.txt", i * 10);
            Directory.CreateDirectory(Path.Combine(src, "emptydir"));
            ShellOps.Silent = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool up = ShellOps.Copy(new[] { src }, dl, IntPtr.Zero);
            Check("the folder copies to the phone", up, $"({sw.Elapsed.TotalSeconds:0.0}s) {ShellOps.LastError}");
            var top = Mtp.Read(dl + "\\" + name); Check("it shows on the phone with every top-level item", top.Count == 9, string.Join(", ", top.Select(t => t.Name)));
            var many = Mtp.Read(dl + "\\" + name + "\\many"); Check("all 300 small files arrived", many.Count == 300, many.Count + " found");
            var big = top.FirstOrDefault(t => t.Name == "big.bin"); Check("the 60 MB file arrived whole", big?.Size == 60_000_000, big?.Size.ToString() ?? "missing");
            string back = Path.Combine(tmp, "back"); Directory.CreateDirectory(back);
            sw.Restart(); bool down = ShellOps.Copy(new[] { dl + "\\" + name }, back, IntPtr.Zero);
            Check("it copies back from the phone", down, $"({sw.Elapsed.TotalSeconds:0.0}s) {ShellOps.LastError}");
            string root = Path.Combine(back, name);
            var got = Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), f => new FileInfo(f).Length) : new Dictionary<string, long>();
            Check("every file came back with its size", expect.Count == got.Count && expect.All(e => got.TryGetValue(e.Key, out var l) && l == e.Value), $"{got.Count}/{expect.Count}");
            Check("the empty folder came back", Directory.Exists(Path.Combine(root, "emptydir")));
            bool del = ShellOps.Delete(new[] { dl + "\\" + name }, IntPtr.Zero, permanent: true);
            bool gone = !Mtp.Read(dl).Any(t => t.Name == name); Check("it deletes from the phone", gone, $"(call returned {del}, still listed: {!gone}, {ShellOps.LastError})");
        }
        catch (Exception ex) { Check("no exception", false, ex.ToString()); }
        finally { ShellOps.Silent = false; try { Directory.Delete(tmp, true); } catch { } }
        return Finish();
        int Finish() { sb.AppendLine(fail == 0 ? "ALL PASS" : fail + " FAILED"); File.WriteAllText(reportFile, sb.ToString()); return fail; }
    }
}
