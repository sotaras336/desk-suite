using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskDrawer;

public static partial class SelfTest
{
    /// Password-protected zips, old Greek names, a lone .gz and the per-kind "More options" entries. Test zips are made by Windows' own tar.exe.
    internal static void ArchiveChecks(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "dd-archive-" + Guid.NewGuid().ToString("N")[..6]), src = Path.Combine(root, "src");
        Directory.CreateDirectory(src);
        try
        {
            var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("some text to pack. ", 500)));
            File.WriteAllBytes(Path.Combine(src, "a.txt"), data);
            void Tar(params string[] args)
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = src };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!; p.WaitForExit();
            }
            foreach (var (kind, option) in new[] { ("ZipCrypto", "zip:encryption=zipcrypt"), ("AES", "zip:encryption=aes256"), ("ZipCrypto stored", "zip:encryption=zipcrypt,zip:compression=store") })
            {
                string zip = Path.Combine(root, kind.Replace(' ', '-') + ".zip"), outDir = zip + " out";
                Tar("--format", "zip", "--options", option, "--passphrase", "pw 123", "-cf", zip, "a.txt");
                bool wrong = LibArchive.PasswordOpens(zip, "nope"), right = LibArchive.PasswordOpens(zip, "pw 123");
                bool refused = false; try { MainWindow.UnzipTo(zip, outDir, null, CancellationToken.None); } catch (IOException) { refused = true; }
                bool nothing = !Directory.Exists(outDir) || !Directory.EnumerateFiles(outDir).Any();
                if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
                MainWindow.UnzipTo(zip, outDir, null, CancellationToken.None, "pw 123");
                check($"password zip ({kind}): right one extracts it, wrong or none writes nothing", !wrong && right && refused && nothing && File.ReadAllBytes(Path.Combine(outDir, "a.txt")).SequenceEqual(data), "");
            }

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string Read(string name, int codePage) => LibArchive.ZipNames.GetString(Encoding.GetEncoding(codePage).GetBytes(name));
            check("zip names: Greek from a DOS code page, UTF-8 and accented Latin are all read",
                Read("Αναφορά τελική.txt", 737) == "Αναφορά τελική.txt" && Read("τα.txt", 737) == "τα.txt" && Read("Καλημέρα.txt", 65001) == "Καλημέρα.txt" && !Read("été Müller.txt", 437).Any(c => c is >= 'Ͱ' and <= 'Ͽ'), "");

            string gz = Path.Combine(root, "notes.txt.gz"), plain = Path.Combine(root, "notes.txt"), cut = Path.Combine(root, "cut.gz");
            using (var g = new GZipStream(File.Create(gz), CompressionLevel.Optimal)) g.Write(data);
            bool lone = MainWindow.LoneGz(gz);
            LibArchive.Gunzip(gz, plain, CancellationToken.None);
            File.WriteAllBytes(cut, File.ReadAllBytes(gz)[..^30]);
            bool caught = false; try { LibArchive.Gunzip(cut, cut + " out", CancellationToken.None); } catch (IOException) { caught = true; }
            string bundle = Path.Combine(root, "bundle.gz"); Tar("-czf", bundle, "a.txt");
            check("a lone .gz becomes its file, a cut one is refused, a tar under a .gz name is left to tar", lone && File.ReadAllBytes(plain).SequenceEqual(data) && caught && !MainWindow.LoneGz(bundle), "");

            ShellMenu.WarmUp();
            foreach (var (ext, entry) in new[] { (".exe", "Run as administrator"), (".iso", "Mount"), (".jpg", "Set as desktop background") })
            {
                var clock = Stopwatch.StartNew(); List<ShellMenu.ShellEntry>? sample;
                while ((sample = ShellMenu.KindSample(ext)) == null && clock.ElapsedMilliseconds < 30000) Thread.Sleep(100);
                check($"More options: {ext} files offer \"{entry}\"", sample?.Any(x => x.Text == entry) == true, "");
            }

            var ask = new PasswordWindow("holiday photos.zip", p => p == "right") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = 0, ShowActivated = false };
            ask.Show(); ask.UpdateLayout();
            if (Environment.GetEnvironmentVariable("DD_SHOT") is { Length: > 0 } png && ask.Content is FrameworkElement el)
            {
                var dv = new DrawingVisual(); using (var dc = dv.RenderOpen()) { var all = new Rect(0, 0, el.ActualWidth + 44, el.ActualHeight + 38); dc.DrawRectangle(ask.Background, null, all); dc.DrawRectangle(new VisualBrush(el), null, new Rect(22, 20, el.ActualWidth, el.ActualHeight)); }
                var shot = new RenderTargetBitmap((int)(el.ActualWidth + 44) * 2, (int)(el.ActualHeight + 38) * 2, 192, 192, PixelFormats.Pbgra32); shot.Render(dv);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(shot)); using var f = File.Create(png); enc.Save(f);
            }
            check("password window: opens in the app's style", ask.ActualHeight is > 100 and < 400, $"{ask.ActualWidth:0}x{ask.ActualHeight:0}");
            ask.Close();

            // files from two folders, as in search results
            string other = Path.Combine(root, "b.txt"); File.WriteAllText(other, "x");
            using (var menu = ShellMenu.Open(IntPtr.Zero, new[] { Path.Combine(src, "a.txt"), other }, false))
            {
                var names = menu?.Items.Where(x => x.Text.Length > 0).Select(x => x.Text).ToList() ?? new();
                check("More options: files from two folders get a full menu", names.Count >= 5, string.Join(" | ", names));
            }
            check("sign-in: an ordinary drive is not asked for a password", !SignIn.Locked(Path.GetPathRoot(root)!), "");
        }
        catch (Exception ex) { check("archive checks ran", false, ex.ToString()); }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
