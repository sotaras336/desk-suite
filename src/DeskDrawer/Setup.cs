using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DeskDrawer;

/// Install / uninstall without an installer, like DeskBar: the downloaded "DeskDrawer-Setup.exe" (any name containing "setup") copies itself to
/// %LOCALAPPDATA%\Programs\DeskDrawer, adds Start menu and Desktop shortcuts plus "Uninstall DeskDrawer", and starts. No administrator rights needed.
public static class Setup
{
    public const string Name = "DeskDrawer";
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);
    public static string Exe => Path.Combine(Dir, Name + ".exe");
    static string StartMenu => Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static bool IsSetupName() => Path.GetFileName(Environment.ProcessPath ?? "").Contains("setup", StringComparison.OrdinalIgnoreCase);

    public static int Install(bool start = true)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            try { File.Delete(Path.Combine(Dir, UninstallMark)); } catch { }   // an uninstall a moment ago: its delayed folder removal must not take this new copy with it
            Instance.HandOff(new[] { "--quit" });   // a copy kept ready in the background holds the exe open
            WaitForInstalledCopies();
            if (!string.Equals(Environment.ProcessPath, Exe, StringComparison.OrdinalIgnoreCase)) CopyIn(Environment.ProcessPath!, Dir);
            if (!File.Exists(Exe)) { Message("DeskDrawer couldn't install: the program file didn't arrive in " + Dir); return 1; }
            Link(Path.Combine(StartMenu, Name + ".lnk"), Exe, "", "DeskDrawer, a file manager");
            Link(Path.Combine(Desktop, Name + ".lnk"), Exe, "", "DeskDrawer, a file manager");
            Link(Path.Combine(StartMenu, "Uninstall " + Name + ".lnk"), Exe, "--uninstall", "Remove DeskDrawer");
            if (start) Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false });
            return 0;
        }
        catch (Exception ex) { Message("DeskDrawer couldn't install:\n" + ex.Message); return 1; }
    }

    /// The open DeskDrawer was asked to quit (--quit on its pipe), but the copy below only waited 5 s: on the test machine an open DeskDrawer was still
    /// holding its exe then, the copy failed and the update stopped at "couldn't install" (launch-test.ps1). So: wait up to 10 s for every DeskDrawer
    /// running from the installed exe to end, and end one that doesn't (it was told to quit; this is an update or a reinstall). Other copies are left alone.
    internal static int WaitForInstalledCopies()
    {
        int n = 0;
        foreach (var p in Process.GetProcessesByName(Name))
            try
            {
                if (p.Id == Environment.ProcessId) continue;
                string? path = null; try { path = p.MainModule?.FileName; } catch { }
                if (!string.Equals(path, Exe, StringComparison.OrdinalIgnoreCase)) continue;
                n++;
                bool gone; while (!(gone = p.WaitForExit(10000)) && Jobs.IsBusy(p.Id)) { }   // copying or moving: never cut off
                if (gone) continue;
                p.Kill(); p.WaitForExit(3000);
            }
            catch { }
        return n;
    }

    const string UninstallMark = "uninstalling";

    /// Puts this build into the program folder. Each file is copied next to its place first and then swapped in, so a copy that fails (the old one is still
    /// running, a full disk) leaves the old file where it was: the folder never ends up without DeskDrawer.exe (4.0 night on the PC: the old exe was set aside,
    /// the new one never arrived, and DeskBar, the taskbar and the desktop shortcut all found nothing).
    /// A build made with "dotnet build" is DeskDrawer.exe plus DeskDrawer.dll and two .json files; the published one is a single exe. Whatever sits beside the
    /// running exe with its name goes along, so both kinds install whole (before, only the exe went, and a "build" copy could not start).
    internal static List<string> CopyIn(string fromExe, string toDir)
    {
        string src = Path.GetDirectoryName(fromExe)!, me = Path.GetFileNameWithoutExtension(fromExe), done = Path.Combine(toDir, Name + ".exe");
        var pairs = new List<(string from, string to)> { (fromExe, done) };
        foreach (var ext in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            var f = Path.Combine(src, me + ext); var t = Path.Combine(toDir, Name + ext);
            if (File.Exists(f)) pairs.Add((f, t)); else if (File.Exists(t)) try { File.Delete(t); } catch { }   // a single-file build: an older build's leftovers would confuse it
        }
        var copied = new List<string>();
        foreach (var (from, to) in pairs)
            for (int i = 0; ; i++)
            {
                try { File.Copy(from, to + ".new", true); File.Move(to + ".new", to, true); copied.Add(to); break; }
                catch (Exception) when (i < 25) { Thread.Sleep(200); }   // the old copy is still closing
            }
        return copied;
    }

    /// Gives folders and Win+E back to File Explorer first, removes the shortcuts, then deletes the program folder once this process has exited.
    /// Your settings (%LOCALAPPDATA%\DeskDrawer) stay, so a reinstall picks up where you left off.
    public static int Uninstall()
    {
        if (MessageBoxW(IntPtr.Zero, "Remove DeskDrawer? Folders and Win+E will open in File Explorer again.", "DeskDrawer", 0x24 /*YESNO | QUESTION*/) != 6) return 1;
        try { DefaultApp.Set(false, Exe); } catch { }
        try { PhoneAutoPlay.Set(false); } catch { }
        Instance.HandOff(new[] { "--quit" }); StartAtSignIn(false); WaitForInstalledCopies();
        foreach (var l in new[] { Path.Combine(StartMenu, Name + ".lnk"), Path.Combine(Desktop, Name + ".lnk"), Path.Combine(StartMenu, "Uninstall " + Name + ".lnk"), Path.Combine(Desktop, "Dexplorer.lnk"), Path.Combine(StartMenu, "Dexplorer.lnk") })
            try { File.Delete(l); } catch { }
        try { File.WriteAllText(Path.Combine(Dir, UninstallMark), ""); } catch { }   // an install in the next 3 s deletes this, and the folder stays
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 > nul & if exist \"{Path.Combine(Dir, UninstallMark)}\" rmdir /s /q \"{Dir}\"") { CreateNoWindow = true, UseShellExecute = false });
        return 0;
    }

    /// "Keep ready": start hidden at sign-in (HKCU Run, so no administrator rights), the way File Explorer is always there.
    /// If it was switched off in Task Manager's Startup apps, that choice stays: Windows keeps it apart from this value.
    public static void StartAtSignIn(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --background"); else k.DeleteValue(Name, false);
        }
        catch { }
        SignInTask(on);
    }

    /// The Run key alone is not enough: Windows starts Run-key programs late (ten minutes after sign-in was measured, and sometimes not at all), so the first folder of the day
    /// opened cold, in seconds instead of half a second. A sign-in task starts the hidden copy right away. Only the installed copy owns the task; it is made once, in the background.
    private static void SignInTask(bool on)
    {
        if (!string.Equals(Environment.ProcessPath, Exe, StringComparison.OrdinalIgnoreCase)) return;
        string script = on
            ? "$t = Get-ScheduledTask -TaskName 'DeskDrawer' -ErrorAction SilentlyContinue; if (-not $t -or $t.Actions[0].Execute -ne '" + Exe.Replace("'", "''") + "') { " +
              "$a = New-ScheduledTaskAction -Execute '" + Exe.Replace("'", "''") + "' -Argument '--background'; $g = New-ScheduledTaskTrigger -AtLogOn -User ([Security.Principal.WindowsIdentity]::GetCurrent().Name); " +
              "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero); Register-ScheduledTask -TaskName 'DeskDrawer' -Action $a -Trigger $g -Settings $s -Force | Out-Null }"
            : "Unregister-ScheduledTask -TaskName 'DeskDrawer' -Confirm:$false -ErrorAction SilentlyContinue";
        // The wait happens inside PowerShell, which is not tied to this process. It used to be a foreground thread here that slept 20 s and then waited for PowerShell:
        // a DeskDrawer told to quit in that time (Setup replacing it with a new version) stayed alive with the exe locked, so the copy could fail, and its
        // folder pipe kept answering, so the freshly installed copy handed its start over to the dying one and nothing opened.
        if (on) script = "Start-Sleep -Seconds 20; " + script;
        try { using var p = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script + "\"") { UseShellExecute = false, CreateNoWindow = true }); if (p != null) try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { } } catch { }
    }

    static void Link(string lnk, string target, string args, string description)
    {
        dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic l = sh.CreateShortcut(lnk); l.TargetPath = target; l.Arguments = args; l.WorkingDirectory = Path.GetDirectoryName(target); l.Description = description; l.IconLocation = target + ",0"; l.Save();
    }

    static void Message(string text) => MessageBoxW(IntPtr.Zero, text, "DeskDrawer", 0x10);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr h, string text, string caption, uint type);
}
