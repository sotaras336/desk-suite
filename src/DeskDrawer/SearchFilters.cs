using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Xml;

namespace DeskDrawer;

/// The extra conditions of a search: when it was changed, how big it is, and whether to look for the words inside files too.
/// Travels in the search's own path (after \u001F, which can't be typed), so Back, Forward and tabs keep it.
public sealed record SearchFilter(string Date = "", DateTime? From = null, DateTime? To = null, int Size = 0, bool Inside = false)
{
    public const char Mark = '\u001F';
    public static readonly (string Id, string Label)[] Dates = { ("", "Any date"), ("today", "Today"), ("week", "This week"), ("month", "This month"), ("year", "This year"), ("custom", "Custom…") };
    private const long KB = 1024, MB = 1024 * KB, GB = 1024 * MB;
    public static readonly (string Label, long Min, long Max)[] Sizes =
    {
        ("Any size", 0, long.MaxValue), ("Under 100 KB", 0, 100 * KB), ("100 KB – 1 MB", 100 * KB, MB), ("1 – 100 MB", MB, 100 * MB), ("100 MB – 1 GB", 100 * MB, GB), ("Over 1 GB", GB, long.MaxValue),
    };

    /// Date or size: enough to search by on its own, with no words.
    public bool Narrows => Date.Length > 0 || Size > 0;
    public bool Any => Narrows || Inside;

    /// From (included) and To (excluded), for the chosen date. Weeks start on Monday.
    public (DateTime From, DateTime To) Range(DateTime today)
    {
        today = today.Date;
        return Date switch
        {
            "today" => (today, DateTime.MaxValue),
            "week" => (today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), DateTime.MaxValue),
            "month" => (new DateTime(today.Year, today.Month, 1), DateTime.MaxValue),
            "year" => (new DateTime(today.Year, 1, 1), DateTime.MaxValue),
            "custom" => (From ?? DateTime.MinValue, To is { } t && t < DateTime.MaxValue.AddDays(-1) ? t.Date.AddDays(1) : DateTime.MaxValue),
            _ => (DateTime.MinValue, DateTime.MaxValue),
        };
    }

    /// A folder has no size of its own, so a size filter leaves folders out.
    public bool Matches(bool isDir, DateTime modified, long size)
    {
        if (Date.Length > 0) { var (from, to) = Range(DateTime.Today); if (modified < from || modified >= to) return false; }
        if (Size > 0) { if (isDir) return false; var s = Sizes[Size]; if (size < s.Min || size >= s.Max) return false; }
        return true;
    }

    /// With no words to rank by: newest first when a date was chosen, else biggest first.
    public double Score(FileEntry e) => Date.Length > 0 ? e.Modified.Ticks : e.Size;

    public string DateLabel => Date != "custom" ? Dates.First(d => d.Id == Date).Label
        : (From, To) switch { ({ } a, { } b) => $"{a:d} – {b:d}", ({ } a, null) => $"Since {a:d}", (null, { } b) => $"Up to {b:d}", _ => "Custom…" };
    public string Describe() => string.Join(", ", new[] { Date.Length > 0 ? DateLabel : null, Size > 0 ? Sizes[Size].Label : null, Inside ? "inside files" : null }.Where(x => x != null));

    public string Suffix => !Any ? "" : Mark + string.Join("|", Date, From?.ToString("yyyyMMdd", CultureInfo.InvariantCulture), To?.ToString("yyyyMMdd", CultureInfo.InvariantCulture), Size.ToString(CultureInfo.InvariantCulture), Inside ? "1" : "");

    public static SearchFilter Parse(string path)
    {
        int at = path.IndexOf(Mark); if (at < 0) return new SearchFilter();
        var p = path[(at + 1)..].Split('|'); if (p.Length != 5) return new SearchFilter();
        static DateTime? Day(string s) => DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        int size = int.TryParse(p[3], out var n) && n >= 0 && n < Sizes.Length ? n : 0;
        return new SearchFilter(Dates.Any(d => d.Id == p[0]) ? p[0] : "", Day(p[1]), Day(p[2]), size, p[4] == "1");
    }
}

/// Looking for words inside one file: plain text and code, Word / Excel / PowerPoint (the XML in their ZIP), and PDF through Windows' own text filter.
public static class FileText
{
    /// Online-only (OneDrive and the like): opening it would download it.
    private const FileAttributes OnlineOnly = (FileAttributes)(0x400000 /*recall on data access*/ | 0x40000 /*recall on open*/) | FileAttributes.Offline;
    public static bool IsOnlineOnly(FileAttributes a) => (a & OnlineOnly) != 0;

    private static readonly HashSet<string> Plain = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".log", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".properties", ".env", ".srt", ".vtt", ".tex", ".bib", ".rtf",
        ".html", ".htm", ".css", ".scss", ".less", ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".vue", ".svelte", ".php", ".py", ".rb", ".pl", ".lua", ".r", ".m", ".sql",
        ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".cs", ".xaml", ".csproj", ".sln", ".java", ".kt", ".swift", ".go", ".rs", ".dart", ".asm", ".s", ".v", ".vhd", ".sv", ".ino",
        ".sh", ".bash", ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".gradle", ".cmake", ".mk", ".gitignore", ".ipynb",
    };
    private static readonly HashSet<string> Office = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm" };

    public static bool CanRead(string ext) => Plain.Contains(ext) || Office.Contains(ext) || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    // shortcut: bigger files are counted as "not read". Raise the caps if that bites.
    private const long MaxText = 20L << 20, MaxPacked = 60L << 20;
    private const int MaxChars = 20 << 20;

    /// Which of the words are in the text: marks them in found, and says whether all are now there. Case and accents don't matter.
    public static bool Mark(string text, string[] tokens, bool[] found)
    {
        bool ascii = Ascii.IsValid(text); string hay = ascii ? text : Matcher.Fold(text); bool all = true;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!found[i]) found[i] = hay.Contains(tokens[i], ascii ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            all &= found[i];
        }
        return all;
    }

    /// True / false: all the words are (not) there, counting those already found (in the name). Null: the file could not be read (too big, locked, damaged).
    public static bool? Contains(string path, long length, string[] tokens, bool[] found, CancellationToken ct)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant(); bool packed = ext == ".pdf" || Office.Contains(ext);
        if (length > (packed ? MaxPacked : MaxText)) return null;
        try
        {
            using var sieve = new Sieve(tokens, found);
            if (ext == ".pdf") return Pdf.Read(path, sieve, ct) ? sieve.End() : null;
            if (packed) { ReadOffice(path, ext, sieve, ct); return sieve.End(); }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            var head = new byte[8192]; int got = fs.ReadAtLeast(head, head.Length, false);
            if (Sniff(head.AsSpan(0, got), out int skip) is not { } encoding) return false;   // binary under a text name: no words in it
            var was = (bool[])found.Clone();
            try { return ReadText(fs, skip, encoding, sieve, ct); }
            catch (DecoderFallbackException)   // not UTF-8 after all: from the start again, as the old Greek code page
            {
                was.CopyTo(found, 0); sieve.Clear();
                return ReadText(fs, 0, Greek, sieve, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// The words looked for in text that arrives piece by piece. The pieces stay small (file-sized strings made the whole window stall each time memory was
    /// cleared), and the end of each one is kept for the next, so words split between two are still found.
    internal sealed class Sieve(string[] tokens, bool[] found) : IDisposable
    {
        private const int Size = 32 * 1024;
        private readonly char[] _buf = ArrayPool<char>.Shared.Rent(Size);
        private readonly int _tail = Math.Min(Size / 2, tokens.Length == 0 ? 0 : tokens.Max(t => t.Length) * 3);   // 3: accents may be written as separate marks
        private int _n;
        public bool All { get; private set; }
        public long Seen { get; private set; }

        /// Where a reader may put the next characters; say how many with Took.
        public Span<char> Room => _buf.AsSpan(_n, Size - _n);
        public void Took(int chars) { _n += chars; Seen += chars; if (_n == Size) Look(); }
        public void Add(ReadOnlySpan<char> text)
        {
            while (text.Length > 0 && !All) { int take = Math.Min(text.Length, Size - _n); text[..take].CopyTo(Room); text = text[take..]; Took(take); }
        }
        public bool End() { if (!All) Look(); return All; }
        public void Clear() { _n = 0; Seen = 0; All = false; }
        public void Dispose() => ArrayPool<char>.Shared.Return(_buf);

        private void Look()
        {
            int cut = _n; if (cut > 1 && char.IsHighSurrogate(_buf[cut - 1])) cut--;   // never half a character
            All = Mark(new string(_buf, 0, cut), tokens, found);
            int keep = Math.Min(_tail, cut); if (keep > 0 && keep < cut && char.IsLowSurrogate(_buf[cut - keep])) keep++;
            _buf.AsSpan(cut - keep, _n - cut + keep).CopyTo(_buf); _n -= cut - keep;
        }
    }

    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);
    private static readonly Encoding Greek = CodePagesEncodingProvider.Instance.GetEncoding(1253)!;

    /// How a text file is written, from its first bytes: UTF-8 or UTF-16 (with or without a mark). Null when it is not text at all.
    private static Encoding? Sniff(ReadOnlySpan<byte> b, out int skip)
    {
        skip = 0;
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { skip = 3; return Utf8Strict; }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { skip = 2; return Encoding.Unicode; }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { skip = 2; return Encoding.BigEndianUnicode; }
        int even = 0, odd = 0;
        for (int i = 0; i < b.Length; i++) if (b[i] == 0) { if ((i & 1) == 0) even++; else odd++; }
        if (odd > b.Length / 5 && even == 0) return Encoding.Unicode;
        if (even > b.Length / 5 && odd == 0) return Encoding.BigEndianUnicode;
        return even + odd > 0 ? null : Utf8Strict;
    }

    private static bool ReadText(FileStream fs, int skip, Encoding encoding, Sieve sieve, CancellationToken ct)
    {
        fs.Position = skip;
        using var r = new StreamReader(fs, encoding, false, 16 * 1024, leaveOpen: true);
        for (int n; !sieve.All && (n = r.Read(sieve.Room)) > 0; sieve.Took(n)) ct.ThrowIfCancellationRequested();
        return sieve.End();
    }

    /// The words of a Word, Excel or PowerPoint file. Runs of one paragraph are joined (a word is often split across them); paragraphs and cells are spaced apart.
    private static void ReadOffice(string path, string ext, Sieve sieve, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        foreach (var part in zip.Entries)
        {
            string n = part.FullName; if (!n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            bool sheet = n.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase);
            bool wanted = ext[1] == 'd' ? n.StartsWith("word/", StringComparison.OrdinalIgnoreCase) && (n.Contains("document") || n.Contains("header") || n.Contains("footer") || n.Contains("notes") || n.Contains("comments"))
                        : ext[1] == 'x' ? sheet || n.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase) || n.StartsWith("xl/comments", StringComparison.OrdinalIgnoreCase)
                        : n.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) || n.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase);
            if (!wanted) continue;
            if (sieve.All || sieve.Seen >= MaxChars) return;
            ct.ThrowIfCancellationRequested();
            using var s = part.Open();
            using var x = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true });
            bool take = false, shared = false; int nodes = 0;
            while (!sieve.All && sieve.Seen < MaxChars && x.Read())
            {
                if ((++nodes & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                if (x.NodeType == XmlNodeType.Element)
                {
                    if (sheet && x.LocalName == "c") shared = x.GetAttribute("t") == "s";   // that cell's <v> is only a number pointing into the shared words
                    take = !x.IsEmptyElement && (x.LocalName == "t" || (sheet && x.LocalName == "v" && !shared));
                    if (x.LocalName is "tab" or "br") sieve.Add(" ");
                }
                else if (x.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace) { if (take) sieve.Add(x.Value); }
                else if (x.NodeType == XmlNodeType.EndElement) { take = false; if (x.LocalName is "p" or "si" or "c" or "text") sieve.Add(" "); }
            }
        }
    }

    /// Windows' own PDF text filter (the one its search index uses), called directly: the index itself is not needed.
    internal static class Pdf
    {
        private static readonly Lazy<Type?> Filter = new(() =>
        {
            try
            {
                using var ext = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@".pdf\PersistentHandler");
                if (ext?.GetValue(null) is not string handler) return null;
                using var add = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"CLSID\{handler}\PersistentAddinsRegistered\{{89BCB740-6119-101A-BCB7-00DD010655AF}}");
                return add?.GetValue(null) is string clsid ? Type.GetTypeFromCLSID(new Guid(clsid)) : null;
            }
            catch { return null; }
        });
        public static bool Available => Filter.Value != null;

        public static bool Read(string path, Sieve sieve, CancellationToken ct)
        {
            if (Filter.Value is not { } type) return false;
            object? com = null; IStream? stream = null;
            try
            {
                com = Activator.CreateInstance(type)!;
                if (SHCreateStreamOnFileEx(path, 0x40 /*read, others may too*/, 0, false, IntPtr.Zero, out stream) != 0) return false;
                if (com is not IPersistStream ps || ps.Load(stream) != 0) return false;
                var f = (IFilter)com;
                if (f.Init(1 | 2 | 4 | 8 | 16, 0, IntPtr.Zero, out _) != 0) return false;
                var buf = new char[4096];
                while (!sieve.All && sieve.Seen < MaxChars && f.GetChunk(out var chunk) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((chunk.Flags & 1 /*text*/) == 0) continue;
                    if (chunk.BreakType != 0 && sieve.Seen > 0) sieve.Add(" ");
                    while (!sieve.All && sieve.Seen < MaxChars)
                    {
                        uint n = (uint)buf.Length; int hr = f.GetText(ref n, buf);
                        if (hr < 0) break;
                        sieve.Add(buf.AsSpan(0, (int)Math.Min(n, (uint)buf.Length)));
                        if (hr == 0x41709 /*last text of this chunk*/) break;
                    }
                }
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
            finally
            {
                if (com != null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
                if (stream != null) Marshal.FinalReleaseComObject(stream);
            }
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IntPtr template, out IStream stream);

        [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistStream { void GetClassID(out Guid id); [PreserveSig] int IsDirty(); [PreserveSig] int Load(IStream stream); }

        [ComImport, Guid("89BCB740-6119-101A-BCB7-00DD010655AF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFilter
        {
            [PreserveSig] int Init(uint flags, uint count, IntPtr attributes, out uint result);
            [PreserveSig] int GetChunk(out StatChunk chunk);
            [PreserveSig] int GetText(ref uint count, [Out, MarshalAs(UnmanagedType.LPArray)] char[] buffer);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StatChunk { public uint Id, BreakType, Flags, Locale; public Guid PropSet; public uint PropKind; public IntPtr PropId; public uint Source, Start, Length; }
    }
}
