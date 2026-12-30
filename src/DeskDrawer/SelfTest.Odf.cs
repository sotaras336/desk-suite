using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace DeskDrawer;

static partial class SelfTest
{
    /// LibreOffice's property add-on (propertyhdl.dll) damages memory when Windows reads an OpenDocument file's details (a right-click menu does), and the app
    /// dies. app.manifest keeps it out of this program: nothing DeskDrawer asks about such a file may load it. DD_ODF_ONLY=1 runs this alone.
    internal static void OdfTest(Action<string, bool, string> check)
    {
        using (var addOn = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{AE424E85-F6DF-4910-A6A9-438797986431}"))
            if (addOn == null) { check("OpenDocument files (nothing to check: LibreOffice is not installed)", true, ""); return; }
        var dir = Path.Combine(Path.GetTempPath(), "desk-odf-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(Path.Combine(dir, "copy"));
        try
        {
            var files = new[] { ("odt", "text"), ("ods", "spreadsheet"), ("odp", "presentation") }.Select(k => OdfFile(Path.Combine(dir, "a." + k.Item1), k.Item2)).ToArray();
            var failed = new List<string>(); bool loaded = false;
            ShellOps.RunSta(() =>
            {
                foreach (var p in files)
                {
                    void Ask(string what, Func<bool> ok) { try { if (!ok()) failed.Add($"{what} {Path.GetExtension(p)}"); } catch (Exception e) { failed.Add($"{what} {Path.GetExtension(p)}: {e.Message}"); } }
                    Ask("icon", () => Thumbs.Get(p, 32, 0x4 /*icon only*/) != null);
                    Ask("right-click menu", () => ShellMenu.CountItems(new[] { p }, IntPtr.Zero) > 0);
                    Ask("cloud mark", () => { Cloud.State(p); return true; });
                    Ask("copy", () => ShellOps.Copy(new[] { p }, Path.Combine(dir, "copy"), IntPtr.Zero));
                    Ask("details", () => { AskAllDetails(p); return true; });   // tooltips and columns ask this; refused now, so nothing to read
                }
                // read here: Windows drops an add-on again when the thread that asked for it ends
                using var me = Process.GetCurrentProcess();
                loaded = me.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("propertyhdl.dll", StringComparison.OrdinalIgnoreCase));
            });
            check("OpenDocument files: icon, menu, cloud mark and copy work", failed.Count == 0, string.Join("; ", failed));
            check("OpenDocument files: LibreOffice's property add-on stays out of DeskDrawer", !loaded, loaded ? "it was loaded" : "");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static string OdfFile(string path, string kind)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string name, string text, CompressionLevel level = CompressionLevel.Optimal) { using var w = new StreamWriter(zip.CreateEntry(name, level).Open(), new System.Text.UTF8Encoding(false)); w.Write(text); }
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:meta=\"urn:oasis:names:tc:opendocument:xmlns:meta:1.0\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"";
        var mime = "application/vnd.oasis.opendocument." + kind;
        Put("mimetype", mime, CompressionLevel.NoCompression);
        Put("meta.xml", $"<office:document-meta {ns} office:version=\"1.2\"><office:meta><dc:title>A title</dc:title><meta:keyword>one</meta:keyword></office:meta></office:document-meta>");
        Put("content.xml", $"<office:document-content {ns} office:version=\"1.2\"><office:body/></office:document-content>");
        Put("META-INF/manifest.xml", $"<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.2\"><manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"{mime}\"/></manifest:manifest>");
        return path;
    }

    private static void AskAllDetails(string path)
    {
        if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99") /*IPropertyStore*/, out var store) == 0 && store != null) Marshal.FinalReleaseComObject(store);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr pbc, int flags, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object store);
}
