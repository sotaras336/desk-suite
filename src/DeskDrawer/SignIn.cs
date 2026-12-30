using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskDrawer;

/// A folder that will not open only because it wants a password (a locked BitLocker drive, a protected network folder): Windows' own box asks for it, as in File Explorer.
internal static class SignIn
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource { public int Scope, Type, DisplayType, Usage; public string? LocalName, RemoteName, Comment, Provider; }
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)] private static extern int WNetAddConnection3(IntPtr owner, ref NetResource resource, string? password, string? user, int flags);

    private static bool _asking;

    /// Connects to "\\server\share". Windows shows its sign-in box only when the server asks for one; true when the share is now open to us.
    internal static bool Connect(IntPtr owner, string share)
    {
        var r = new NetResource { Type = share.EndsWith('$') ? 0 /*any*/ : 1 /*disk*/, RemoteName = share };
        return WNetAddConnection3(owner, ref r, null, null, 0x8 /*CONNECT_INTERACTIVE*/) == 0;
    }

    /// A drive locked by BitLocker (the shell tells that to anyone; no admin needed).
    internal static bool Locked(string root)
    {
        try
        {
            if (Directory.Exists(root)) return false;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            object? v = shell.NameSpace(17).ParseName(root).ExtendedProperty("System.Volume.BitLockerProtection");
            return v is int state && state == 6;
        }
        catch { return false; }
    }

    private static bool Unlock(string root)
    {
        using var box = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bdeunlock.exe"), root[..2]) { UseShellExecute = true });
        box?.WaitForExit();
        return true;
    }

    /// The box needs a thread of its own: the window stays alive behind it.
    internal static void OnSta(Action work)
    {
        var t = new Thread(() => work()) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start();
    }

    /// False when there is nothing to ask for. Otherwise asks, then calls opened (the folder can be read now) or failed.
    internal static bool Offer(Window window, string path, Action opened, Action failed)
    {
        string root = Reach.RootOf(path);
        Func<bool> ask;
        if (root.StartsWith(@"\\", StringComparison.Ordinal) && !root.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            IntPtr owner = new WindowInteropHelper(window).Handle; ask = () => Connect(owner, root.TrimEnd('\\'));
        }
        else if (root.Length == 3 && Locked(root)) ask = () => Unlock(root);
        else return false;
        if (_asking) return true;   // one box at a time
        _asking = true;
        OnSta(() =>
        {
            bool ok = false; try { ok = ask(); } catch { }
            window.Dispatcher.BeginInvoke(() => { _asking = false; Reach.Forget(root); if (ok && Reach.Dir(path)) opened(); else failed(); });
        });
        return true;
    }
}
