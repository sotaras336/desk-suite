using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeskDrawer;

/// "Open folders with DeskDrawer": per-user registry entries (HKCU only, nothing of Windows is changed) that make a folder or drive's default action
/// DeskDrawer, and point Win+E (the "This PC" item's new-window action) at it. Switching it off removes exactly those entries, and File Explorer is back.
public static class DefaultApp
{
    private const string Verb = "deskdrawer", OldVerb = "dexplorer";   // DeskDrawer was called Dexplorer: its old entries are moved over once
    private const string WinE = @"Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow";
    private static readonly string[] Classes = { "Directory", "Drive" };

    public static bool IsOn => Registry.CurrentUser.OpenSubKey(@"Software\Classes\Directory\shell")?.GetValue("") as string == Verb;

    public static void Set(bool on, string exe) => Set(on, exe, Verb);

    /// Dexplorer's "open folders" switch, if it was on, now points at DeskDrawer.
    public static void MigrateFromDexplorer(string exe)
    {
        if (Registry.CurrentUser.OpenSubKey(@"Software\Classes\Directory\shell")?.GetValue("") as string != OldVerb) return;
        Set(false, exe, OldVerb); Set(true, exe, Verb);
    }

    private static void Set(bool on, string exe, string verb)
    {
        var cu = Registry.CurrentUser;
        foreach (var cls in Classes)
        {
            string shell = $@"Software\Classes\{cls}\shell";
            if (on)
            {
                using (var k = cu.CreateSubKey(shell)) k.SetValue("", verb);
                using (var k = cu.CreateSubKey($@"{shell}\{verb}")) k.SetValue("", "Open in DeskDrawer");
                using (var k = cu.CreateSubKey($@"{shell}\{verb}\command")) k.SetValue("", $"\"{exe}\" \"%1\"");
            }
            else
            {
                using (var k = cu.OpenSubKey(shell, true)) if (k?.GetValue("") as string == verb) k.DeleteValue("", false);
                cu.DeleteSubKeyTree($@"{shell}\{verb}", false);
            }
        }
        if (on) { using var k = cu.CreateSubKey(WinE + @"\command"); k.SetValue("", $"\"{exe}\" shell:Home"); k.SetValue("DelegateExecute", ""); }
        else cu.DeleteSubKeyTree(WinE, false);
        AutoPlay(on, exe); Places(on, exe); Verbs(on, exe);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);   // SHCNE_ASSOCCHANGED: tell the shell right away
    }

    /// The desktop icons This PC, Network and Recycle Bin (and Libraries) open with their own "open" action, which asks for File Explorer's window. Per-user, that action
    /// is pointed at DeskDrawer's own page for each, so the double click starts DeskDrawer directly and no Explorer window ever shows (proved with a probe: Explorer runs the
    /// HKCU command instead of opening its window). Off removes only the entries that name DeskDrawer.
    internal static readonly (string Clsid, string Tag)[] PlaceIcons =
    {
        ("{645FF040-5081-101B-9F08-00AA002F954E}", "bin:"), ("{20D04FE0-3AEA-1069-A2D8-08002B30309D}", "shell:ThisPC"),
        ("{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", "net:"), ("{031E4825-7B94-4DC3-B131-E946B44C8DD5}", "shell:Libraries"),
    };
    public static void Places(bool on, string exe, string classes = @"Software\Classes")
    {
        var cu = Registry.CurrentUser;
        foreach (var (clsid, tag) in PlaceIcons)
            if (Point($@"{classes}\CLSID\{clsid}\shell\open", on, exe, tag) && !on)
                foreach (var parent in new[] { $@"{classes}\CLSID\{clsid}\shell", $@"{classes}\CLSID\{clsid}" }) try { cu.DeleteSubKey(parent, false); } catch (InvalidOperationException) { break; }   // only while empty
    }

    /// An app can ask for a folder's "open" or "explore" by name, which skips the default verb above and got File Explorer, so those two point at DeskDrawer too.
    public static void Verbs(bool on, string exe, string classes = @"Software\Classes")
    {
        foreach (var cls in Classes) foreach (var verb in new[] { "open", "explore" }) Point($@"{classes}\{cls}\shell\{verb}", on, exe, "%1");
    }

    /// Points one verb at DeskDrawer, or with off removes it. Another program's command is never touched (false: left as it was).
    private static bool Point(string key, bool on, string exe, string arg)
    {
        var cu = Registry.CurrentUser;
        string old; using (var k = cu.OpenSubKey(key + @"\command")) old = k?.GetValue("") as string ?? "";
        bool ours = old.Contains("DeskDrawer", StringComparison.OrdinalIgnoreCase) || old.Contains("Dexplorer", StringComparison.OrdinalIgnoreCase);
        if (on ? old.Length > 0 && !ours : !ours) return false;
        if (!on) { cu.DeleteSubKeyTree(key, false); return true; }
        using (var k = cu.CreateSubKey(key + @"\command")) { k.SetValue("", $"\"{exe}\" \"{arg}\""); k.SetValue("DelegateExecute", ""); }
        return true;
    }

    /// A plugged-in disk is opened by AutoPlay, whose "Open folder" asks for Folder\open (File Explorer) and skips the Drive default above,
    /// so DeskDrawer is its own AutoPlay choice. Only Windows' "Open folder" is replaced: "Take no action" and other apps stay.
    // shortcut: if DeskDrawer.exe goes missing, DeskBar's folder fallback removes the verb but not this choice; teach deskapps.cpp if that bites.
    public static void AutoPlay(bool on, string exe)
    {
        const string root = @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", ours = "DeskDrawerOpenFolder", windows = "MSOpenFolder";
        var cu = Registry.CurrentUser;
        if (on)
        {
            using (var k = cu.CreateSubKey($@"{root}\Handlers\{ours}"))
            {
                k.SetValue("Action", "Open folder to view files"); k.SetValue("Provider", "DeskDrawer"); k.SetValue("DefaultIcon", $"{exe},0");
                k.SetValue("InvokeProgID", "Drive"); k.SetValue("InvokeVerb", Verb);
            }
            using (var k = cu.CreateSubKey($@"{root}\EventHandlers\StorageOnArrival")) k.SetValue(ours, "");
        }
        else
        {
            cu.DeleteSubKeyTree($@"{root}\Handlers\{ours}", false);
            using var k = cu.OpenSubKey($@"{root}\EventHandlers\StorageOnArrival", true); k?.DeleteValue(ours, false);
        }
        foreach (var choice in new[] { "UserChosenExecuteHandlers", "EventHandlersDefaultSelection" })
        {
            using var k = cu.CreateSubKey($@"{root}\{choice}\StorageOnArrival");
            var now = k.GetValue("") as string;
            if (on ? string.IsNullOrEmpty(now) || now == windows : now == ours) k.SetValue("", on ? ours : windows);
        }
    }

    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr a, IntPtr b);
}
