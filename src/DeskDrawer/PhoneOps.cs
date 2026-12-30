using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeskDrawer;

/// Rename and new folder on a phone, through the same file engine File Explorer uses. A phone can answer "done" without doing anything, so the folder is
/// read again afterwards. (A plain folder stands in for the phone in the self-test.)
public static partial class ShellOps
{
    private static List<(string Name, bool IsDir)> Listing(string dir) => Mtp.Is(dir) ? Mtp.Read(dir).Select(i => (i.Name, i.IsDir)).ToList()
        : new DirectoryInfo(dir).GetFileSystemInfos().Select(i => (i.Name, i is DirectoryInfo)).ToList();

    private static int PhoneOp(IntPtr owner, Func<IFileOperation, int> queue) => Mtp.Sta(() =>
    {
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOperation)!)!;
        try
        {
            int hr = op.SetOperationFlags(FOF_SILENT | FOF_NOERRORUI | (Silent ? (uint)FOF_NOCONFIRMATION : 0));
            if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);
            if (hr >= 0) hr = queue(op);
            return hr >= 0 ? op.PerformOperations() : hr;
        }
        finally { Marshal.FinalReleaseComObject(op); }
    });

    private static string Why(int hr) => hr >= 0 ? "" : " " + Explain(hr);

    /// One change to a phone at a time: two new folders would pick the same number, and a save must not run while its file is being renamed.
    internal static readonly object PhoneLock = new();

    /// Null = renamed, and seen under the new name; else the sentence to show.
    public static string? RenameOnPhone(string path, string name, IntPtr owner)
    {
        try
        {
            string dir = Mtp.Is(path) ? Mtp.Parent(path)! : Path.GetDirectoryName(path)!, old = Mtp.Is(path) ? Mtp.Leaf(path) : Path.GetFileName(path);
            if (!name.Equals(old, StringComparison.OrdinalIgnoreCase) && Listing(dir).Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return $"“{name}” already exists here.";
            int hr = PhoneOp(owner, op => Mtp.Open(path, out int found) is { } item ? op.RenameItem(item, name, IntPtr.Zero) : found);
            return Listing(dir).Any(i => i.Name == name) ? null : "The phone didn't rename it." + Why(hr);
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// Makes "New folder" (or "New folder (2)"...). Path = the folder made; Error = the sentence to show.
    public static (string? Path, string? Error) NewFolderOnPhone(string dir, IntPtr owner)
    {
        lock (PhoneLock) try
        {
            var taken = Listing(dir).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string name = "New folder"; for (int i = 2; taken.Contains(name); i++) name = $"New folder ({i})";
            int hr = PhoneOp(owner, op => Mtp.Open(dir, out int found) is { } parent ? op.NewItem(parent, 0x10 /*FILE_ATTRIBUTE_DIRECTORY*/, name, null, IntPtr.Zero) : found);
            return Listing(dir).Any(i => i.IsDir && i.Name == name) ? (dir + "\\" + name, null) : (null, "The phone didn't make the folder." + Why(hr));
        }
        catch (Exception ex) { return (null, ex.Message); }
    }
}

/// Windows' AutoPlay choice for each phone it knows. While DeskDrawer opens phones itself the choice is "Take no action", so a File Explorer window
/// never appears beside DeskDrawer's. What was there before is kept next to it and put back when the switch goes off.
internal static class PhoneAutoPlay
{
    internal const string Real = @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers";
    private const string Nothing = "MSTakeNoAction", Before = "DeskDrawerBefore";

    internal static string Root = Real;   // the self-test points this at keys of its own

    internal static void Set(bool on, string? root = null)
    {
        root ??= Root; var cu = Registry.CurrentUser;
        using var known = cu.OpenSubKey($@"{root}\KnownDevices"); if (known == null) return;
        foreach (var device in known.GetSubKeyNames())   // phones and tablets only: USB disks are never listed here
            foreach (var choice in new[] { "UserChosenExecuteHandlers", "EventHandlersDefaultSelection" })
            {
                if (!on)
                {
                    using var old = cu.OpenSubKey($@"{root}\{choice}\{device}", true);
                    if (old?.GetValue(Before) is not string was) continue;
                    if (was.Length == 0) old.DeleteValue("", false); else old.SetValue("", was);
                    old.DeleteValue(Before, false); continue;
                }
                using var k = cu.CreateSubKey($@"{root}\{choice}\{device}");
                string now = k.GetValue("") as string ?? ""; if (now == Nothing) continue;
                k.SetValue(Before, now);   // the latest choice that is not ours, also one made in Windows while the switch was on
                k.SetValue("", Nothing);
            }
    }
}
