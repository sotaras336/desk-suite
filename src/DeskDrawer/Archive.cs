using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskDrawer;

/// Reads an archive through libarchive, the library behind Windows' own tar.exe. Used for what .NET cannot do: password-protected zips (ZipCrypto and
/// AES) and a single compressed file (.gz), where .NET returns a cut file as if it were whole. In-process, so the password never goes on a command line.
internal sealed class LibArchive : IDisposable
{
    private const string Dll = "archiveint.dll";
    [DllImport(Dll)] private static extern IntPtr archive_read_new();
    [DllImport(Dll)] private static extern int archive_read_support_format_zip(IntPtr a);
    [DllImport(Dll)] private static extern int archive_read_support_format_raw(IntPtr a);
    [DllImport(Dll)] private static extern int archive_read_support_filter_gzip(IntPtr a);
    [DllImport(Dll)] private static extern int archive_read_add_passphrase(IntPtr a, byte[] passphrase);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int archive_read_open_filename_w(IntPtr a, string path, nint blockSize);
    [DllImport(Dll)] private static extern int archive_read_next_header(IntPtr a, out IntPtr entry);
    [DllImport(Dll)] private static extern long archive_entry_size(IntPtr entry);
    [DllImport(Dll)] private static extern nint archive_read_data(IntPtr a, byte[] buf, nint size);
    [DllImport(Dll)] private static extern IntPtr archive_error_string(IntPtr a);
    [DllImport(Dll)] private static extern int archive_read_free(IntPtr a);
    [DllImport("kernel32.dll")] private static extern int GetOEMCP();

    private IntPtr _a = archive_read_new();
    private IntPtr _entry;

    private LibArchive() { }

    private static LibArchive Open(string path, Action<IntPtr> setup)
    {
        var l = new LibArchive();
        setup(l._a);
        if (archive_read_open_filename_w(l._a, path, 1 << 16) < 0) { var e = l.Error(); l.Dispose(); throw e; }
        return l;
    }

    public static LibArchive Zip(string path, string password) => Open(path, a =>
    {
        archive_read_support_format_zip(a);
        // zips carry no note of how the password was turned into bytes: try the usual ways
        foreach (var p in new[] { Encoding.UTF8, CodePage(GetOEMCP()), CodePage(737), CodePage(1253), CodePage(1252) }.Select(x => x.GetBytes(password)).DistinctBy(Convert.ToHexString))
            archive_read_add_passphrase(a, p.Append((byte)0).ToArray());
    });

    /// One gzip-compressed file to target. Throws on a cut or damaged file.
    public static void Gunzip(string path, string target, CancellationToken ct)
    {
        using var l = Open(path, a => { archive_read_support_filter_gzip(a); archive_read_support_format_raw(a); });
        l.Next();
        var buf = new byte[1 << 17];
        using var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        for (int n; (n = l.Read(buf)) > 0;) { ct.ThrowIfCancellationRequested(); dst.Write(buf, 0, n); }
        // libarchive notices a cut file but not a wrong checksum, and .NET the other way round: ask both
        try { using var g = new GZipStream(File.OpenRead(path), CompressionMode.Decompress); for (int n; (n = g.Read(buf)) > 0;) ct.ThrowIfCancellationRequested(); }
        catch (InvalidDataException) { throw new IOException("This .gz file is damaged."); }
    }

    /// Moves to the next entry and returns its size. Running out of entries is an error, the caller knows how many there are.
    public long Next()
    {
        int r = archive_read_next_header(_a, out _entry);
        if (r != 0 && r != -20) throw Error();   // -20: a warning (a name it could not convert), the entry is still there
        return archive_entry_size(_entry);
    }

    public int Read(byte[] buf)
    {
        nint n = archive_read_data(_a, buf, buf.Length);
        return n >= 0 ? (int)n : throw Error();
    }

    private IOException Error() => new("Windows couldn't read this archive: " + (Marshal.PtrToStringUTF8(archive_error_string(_a)) ?? "unknown error"));

    public void Dispose() { if (_a != IntPtr.Zero) { archive_read_free(_a); _a = IntPtr.Zero; } }

    private static Encoding CodePage(int cp)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(cp);
    }

    /// True when the password opens the zip. Reads the smallest protected file (all of it when small, so its checksum is checked too).
    public static bool PasswordOpens(string zip, string password)
    {
        int index = -1; long size = long.MaxValue;
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Read, ZipNames))
            for (int i = 0; i < z.Entries.Count; i++)
                if (z.Entries[i] is { IsEncrypted: true } e && e.Length > 0 && e.Length < size) { index = i; size = e.Length; }
        if (index < 0) return true;   // only empty files: nothing to check against
        using var l = Zip(zip, password);
        for (int i = 0; i <= index; i++) l.Next();
        var buf = new byte[1 << 16];
        try { for (long done = 0; l.Read(buf) is > 0 and var n && (done += n) < 4 << 20;) { } return true; }
        catch (IOException ex) when (ex.Message.Contains("passphrase", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("CRC", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("decompression", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Authentication", StringComparison.OrdinalIgnoreCase)) { return false; }
    }

    /// How names inside a zip are read when the zip does not say they are UTF-8.
    public static readonly Encoding ZipNames = new OldZipNames();

    /// Old zips store names in the maker's DOS code page: Greek Windows uses 737. UTF-8 if it parses as that; else Greek when a whole word is made of
    /// high bytes (accented Latin words have ASCII letters between them); else this PC's own code page.
    private sealed class OldZipNames : Encoding
    {
        private static string Decode(byte[] b, int index, int count)
        {
            try { return new UTF8Encoding(false, true).GetString(b, index, count); } catch (DecoderFallbackException) { }
            string raw = Latin1.GetString(b, index, count);
            bool greek = Regex.IsMatch(raw, @"[\x80-\xFF]{3}|(?<![A-Za-z\x80-\xFF])[\x80-\xFF]{2}(?![A-Za-z\x80-\xFF])");
            return CodePage(greek ? 737 : GetOEMCP()).GetString(b, index, count);
        }
        public override int GetCharCount(byte[] bytes, int index, int count) => Decode(bytes, index, count).Length;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            var s = Decode(bytes, byteIndex, byteCount); s.CopyTo(0, chars, charIndex, s.Length); return s.Length;
        }
        public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }
}
