using System.ComponentModel;
using System.IO;
using System.Windows.Media;

namespace DeskDrawer;

/// One row of the file list. The icon and the type name arrive later from the icon worker, so the list shows up at once.
public sealed class FileEntry : INotifyPropertyChanged
{
    public string Name { get; private set; }
    public string FullPath { get; }
    public bool IsDir { get; }
    public DateTime Modified { get; private set; }
    public string ModifiedText { get; private set; }
    /// The folder changed on disk and this item is still there: take its new size and date, keep everything else (icon, thumbnail, folder size, selection).
    /// True when something a column shows has changed.
    public bool Update(FileEntry fresh)
    {
        bool ch = false;
        if (BaseCloud != fresh.BaseCloud) { BaseCloud = fresh.BaseCloud; Cloud = fresh.BaseCloud; ch = true; }
        if (Modified != fresh.Modified) { Modified = fresh.Modified; ModifiedText = fresh.ModifiedText; Raise(nameof(Modified)); Raise(nameof(ModifiedText)); ch = true; }
        if (!IsDir && _size != fresh._size) { _size = fresh._size; _sizeText = fresh._sizeText; Raise(nameof(Size)); Raise(nameof(SizeText)); ch = true; if (_thumb != null) { ThumbPx = 0; } }   // a picture that was rewritten gets a new thumbnail on the next request
        return ch;
    }
    /// The name on screen while a phone is renaming the file (the path follows when the folder is read again).
    public void ShowAs(string name) { Name = name; Raise(nameof(Name)); }
    private long _size; private string _sizeText = "";
    public long Size => _size;
    public string SizeText => _sizeText;
    /// A folder's size arrives later from FolderSizes (it has to add up everything inside).
    public void SetFolderSize(long bytes) { _size = bytes; _sizeText = FormatSize(bytes); Raise(nameof(Size)); Raise(nameof(SizeText)); }
    public string Ext { get; }
    /// "What's filling my disk": this row's part of the folder (0 to 1), for its bar.
    public double Share { get; private set; }
    public double BarWidth => Share * 150;
    public string ShareText => Share <= 0 ? "" : Share < 0.01 ? "<1%" : Share.ToString("0%");
    public void SetShare(double share) { if (share == Share) return; Share = share; Raise(nameof(BarWidth)); Raise(nameof(ShareText)); }
    public string? Origin { get; init; }   // the Recycle Bin: where it was before it was deleted
    public string Folder => Origin ?? Path.GetDirectoryName(FullPath) ?? "";   // the Folder column of search results
    public bool IsHidden { get; }   // shown dimmed, like File Explorer
    /// "Group by": the heading this item sits under and that heading's place in the order (Today before Yesterday...).
    public double Score { get; set; }   // search results: how well the name fits (higher is better)
    public string Group { get; set; } = "";
    public int GroupRank { get; set; }

    private CloudMark _cloud;
    /// OneDrive's mark on the row (None outside OneDrive). BaseCloud is what the attributes said; Cloud.Refine may sharpen Cloud afterwards.
    public CloudMark Cloud { get => _cloud; set { if (_cloud != value) { _cloud = value; Raise(nameof(Cloud)); } } }
    public CloudMark BaseCloud { get; private set; }
    private ImageSource? _icon; private string _type; private bool _renaming; private string _editName = "";
    /// Inline rename: the name cell swaps its label for a text box while this is true.
    private bool _cut;
    public bool IsCut { get => _cut; set { if (_cut != value) { _cut = value; Raise(nameof(IsCut)); } } }   // cut to the clipboard, not pasted yet: drawn dimmed
    public bool IsRenaming { get => _renaming; set { _renaming = value; Raise(nameof(IsRenaming)); } }
    public string EditName { get => _editName; set { _editName = value; Raise(nameof(EditName)); } }
    public ImageSource? Icon { get => _icon; set { _icon = value; Raise(nameof(Icon)); Raise(nameof(Big)); } }

    private ImageSource? _thumb;
    public int ThumbPx { get; private set; }
    /// The picture for tiles and icon views: a real thumbnail once ThumbLoader has one, the small icon until then.
    public ImageSource? Big => _thumb ?? _icon;
    public void SetThumb(ImageSource s, int px) { _thumb = s; ThumbPx = px; Raise(nameof(Big)); }
    public void DropThumb() { if (_thumb == null) return; _thumb = null; ThumbPx = 0; Raise(nameof(Big)); }   // scrolled far away: the picture goes back to Windows' own thumbnail cache, fetched again on the way back
    public string TypeText { get => _type; set { _type = value; Raise(nameof(TypeText)); } }

    public FileEntry(FileSystemInfo fi)
    {
        Name = fi.Name; FullPath = fi.FullName; IsDir = (fi.Attributes & FileAttributes.Directory) != 0;
        Ext = IsDir ? "" : Path.GetExtension(Name).ToLowerInvariant();
        IsHidden = (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        _size = fi is FileInfo f ? SafeLength(f) : 0;
        Modified = SafeTime(fi);
        ModifiedText = Modified == DateTime.MinValue ? "" : Modified.ToString("g");
        _sizeText = IsDir ? "" : FormatSize(_size);
        _type = IsDir ? "File folder" : Ext.Length > 1 ? Ext.TrimStart('.').ToUpperInvariant() + " file" : "File";
        _cloud = BaseCloud = DeskDrawer.Cloud.From(FullPath, fi.Attributes, IsDir);
    }

    /// A row of a phone's folder: there is no file on disk to ask, the phone's own answers are given.
    public FileEntry(string fullPath, string name, bool isDir, long size, DateTime modified, bool hidden)
    {
        Name = name; FullPath = fullPath; IsDir = isDir; Ext = isDir ? "" : Path.GetExtension(name).ToLowerInvariant(); IsHidden = hidden;
        _size = size; Modified = modified; ModifiedText = modified == DateTime.MinValue ? "" : modified.ToString("g");
        _sizeText = isDir ? "" : FormatSize(size);
        _type = isDir ? "File folder" : Ext.Length > 1 ? Ext.TrimStart('.').ToUpperInvariant() + " file" : "File";
    }

    private static long SafeLength(FileInfo f) { try { return f.Length; } catch { return 0; } }
    private static DateTime SafeTime(FileSystemInfo fi) { try { return fi.LastWriteTime; } catch { return DateTime.MinValue; } }

    /// Picks the unit that fits: "512 B", "745 KB", "19.3 MB", "2.4 GB".
    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double v = bytes / 1024.0; string[] unit = { "KB", "MB", "GB", "TB" }; int i = 0;
        while (v >= 1024 && i < 3) { v /= 1024; i++; }
        return (i == 0 ? Math.Round(v).ToString("N0") : v.ToString(v >= 100 ? "N0" : "N1")) + " " + unit[i];
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
