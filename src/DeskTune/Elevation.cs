using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DeskTune;

/// Administrator rights (services and machine-wide settings need them) and the Windows restore point made before the first such change.
public static class Elevation
{
    public static bool IsAdmin { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// Can the administrator prompt give THIS account its rights? On an account that isn't an administrator, Windows asks for another account's
    /// password and DeskTune would then change that account's settings, apps and undo log instead of yours.
    public static bool CanElevate { get; } = MayElevate(IsAdmin, ElevationType());
    public static bool MayElevate(bool isAdmin, int elevationType) => isAdmin || elevationType == 3;   // 3 = an administrator running without the rights (yet)

    /// The backstop (started with "Run as different user", say): running with rights as someone other than the person signed in.
    public static bool OtherAccount => IsAdmin && SignedInUser() is { } them && them != WindowsIdentity.GetCurrent().User;

    private static int ElevationType() { using var me = WindowsIdentity.GetCurrent(); return GetTokenInformation(me.Token, 18 /*TokenElevationType*/, out int t, 4, out _) ? t : 0; }

    /// Whoever owns the desktop (the shell window's process). null when there is none to ask.
    internal static SecurityIdentifier? SignedInUser()
    {
        try
        {
            if (GetWindowThreadProcessId(GetShellWindow(), out int pid) == 0) return null;
            IntPtr p = OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid); if (p == IntPtr.Zero) return null;
            try
            {
                if (!OpenProcessToken(p, 0x000A /*TOKEN_QUERY | TOKEN_DUPLICATE*/, out var t)) return null;
                try { using var them = new WindowsIdentity(t); return them.User; } finally { CloseHandle(t); }
            }
            finally { CloseHandle(p); }
        }
        catch { return null; }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int size, out int got);

    /// Starts DeskTune again with the Windows administrator prompt. False if the user said no.
    public static bool RestartAsAdmin(string args = "")
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" }); return true; }
        catch { return false; }   // the UAC prompt was declined
    }

    private static bool _pointMade;
    public static bool PointDue => !_pointMade && IsAdmin;

    /// One restore point per DeskTune session, before the first administrator change. Windows itself skips it if one was made in the last 24 h.
    /// Returns a message for the status line.
    public static string EnsureRestorePoint()
    {
        if (_pointMade || !IsAdmin) return "";
        _pointMade = true;
        try
        {
            long? newest = NewestPoint();
            var info = new RESTOREPOINTINFOW { dwEventType = 100 /*BEGIN_SYSTEM_CHANGE*/, dwRestorePtType = 12 /*MODIFY_SETTINGS*/, szDescription = "Before DeskTune changes" };
            if (!SRSetRestorePointW(ref info, out var st)) return st.nStatus == 1058 ? "System Restore is off on this PC, so no restore point was made." : "Windows didn't make a restore point.";
            var end = new RESTOREPOINTINFOW { dwEventType = 101 /*END_SYSTEM_CHANGE*/, llSequenceNumber = st.llSequenceNumber };
            SRSetRestorePointW(ref end, out _);
            return PointMessage(newest, st.llSequenceNumber);
        }
        catch { return "Windows didn't make a restore point."; }
    }

    /// Windows also answers "done" when it skips one (it makes one a day), handing back the number of the earlier one. So only a number
    /// higher than the newest point from before counts as made.
    public static string PointMessage(long? newestBefore, long got) =>
        newestBefore == null ? "Asked Windows for a restore point (it makes only one a day)."
        : got > newestBefore ? "Restore point made."
        : "No new restore point: Windows makes only one a day, so the earlier one is the newest.";

    /// The newest restore point's number, 0 when there are none, null when Windows won't say.
    private static long? NewestPoint()
    {
        try
        {
            const string script = "try { $n = 0; Get-ComputerRestorePoint -ErrorAction Stop | ForEach-Object { if ($_.SequenceNumber -gt $n) { $n = $_.SequenceNumber } }; $n } catch { 'unknown' }";
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            var text = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(30000)) { try { p.Kill(true); } catch { } return null; }
            return long.TryParse(text.Result.Trim(), out var n) ? n : null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct RESTOREPOINTINFOW { public int dwEventType; public int dwRestorePtType; public long llSequenceNumber; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szDescription; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct STATEMGRSTATUS { public int nStatus; public long llSequenceNumber; }
    [DllImport("srclient.dll", CharSet = CharSet.Unicode)] private static extern bool SRSetRestorePointW(ref RESTOREPOINTINFOW info, out STATEMGRSTATUS status);
}
