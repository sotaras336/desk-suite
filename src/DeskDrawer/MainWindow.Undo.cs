using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DeskDrawer;

/// Ctrl+Z: takes back the last rename, move, copy or new item. Only what DeskDrawer itself did, and only while it is still safe to: a move goes back
/// only if nothing has taken the old name since, a copy is undone by sending the copies (never the originals) to the Recycle Bin.
public partial class MainWindow
{
    private sealed record UndoStep(string Label, Func<IntPtr, bool> Run);
    private readonly List<UndoStep> _undo = new();

    private void PushUndo(string label, Func<IntPtr, bool> run) { _undo.Add(new UndoStep(label, run)); if (_undo.Count > 50) _undo.RemoveAt(0); }

    private void Undo()
    {
        if (_undo.Count == 0) { Flash("Nothing to undo"); return; }
        var u = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        var h = Hwnd;
        RunOp(() =>
        {
            ShellOps.LastError = null; bool ok = u.Run(h);
            if (!ok && ShellOps.LastError == null) ShellOps.LastError = "Couldn't undo the " + u.Label + ". It may have been changed or emptied from the Recycle Bin since";   // never end silently: the message used to be stale or empty
            return ok;
        }, null, null, () => Flash("Undid " + u.Label));
    }

    private static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// Size + last-write time of a file (a move keeps both), or null for a folder / anything unreadable.
    internal static string? Sig(string p) { try { var f = new FileInfo(p.TrimEnd('\\')); return f.Exists ? f.Length + "|" + f.LastWriteTimeUtc.Ticks : null; } catch { return null; } }

    /// What a move's undo may safely put back where (to, from), and how many it has to leave.
    internal static (List<(string From, string To)> Back, int Left) PlanMoveBack(IEnumerable<(string From, string To, string? Sig)> moved)
    {
        var back = new List<(string From, string To)>(); int left = 0;
        foreach (var g in moved.GroupBy(x => x.To, StringComparer.OrdinalIgnoreCase))
        {
            var items = g.ToList();
            if (!Exists(g.Key)) { left += items.Count; continue; }
            if (items.Count == 1) { if (!Exists(items[0].From)) back.Add((items[0].From, g.Key)); else left++; continue; }
            string? here = Sig(g.Key);
            var hits = items.Where(x => here != null && x.Sig == here && !Exists(x.From)).ToList();
            if (hits.Count == 1) back.Add((hits[0].From, g.Key));
            left += items.Count - (hits.Count == 1 ? 1 : 0);
        }
        return (back, left);
    }

    /// Copy or move through the shell (its own progress and conflict dialogs), remembering how to take it back.
    private void Transfer(IList<string> src, string dest, bool move, bool sameFolder, bool fromClipboard = false)
    {
        var h = Hwnd;
        var landed = src.Select(p => Path.Combine(dest, Path.GetFileName(p.TrimEnd('\\')))).ToList();
        // only items that did not exist at the destination before can be undone safely (anything else was replaced or renamed by the shell)
        // (Sig = what the item looked like before: told apart again later when several items with the same name land on one name)
        var fresh = src.Select((p, i) => (From: p, To: landed[i], Sig: Sig(p))).Where(x => !Exists(x.To)).ToList();
        bool phone = Mtp.Is(dest) || src.Any(Mtp.Is), allCount = phone || (!move && sameFolder);   // nothing to check: a phone has no paths to ask, "keep both" copies have new names
        var left = new List<string>();   // what did not move / arrive (skipped, or the job was stopped)
        RunOp(() =>
        {
            bool ok = move ? ShellOps.Move(src, dest, h) : ShellOps.Copy(src, dest, h, keepBothOnCollision: sameFolder);
            if (!allCount) left = NotLanded(src.Select((p, i) => (p, landed[i], fresh.Any(x => x.From == p))).ToList(), move);
            if (fromClipboard && move) Dispatcher.BeginInvoke(() => KeepCut(src, ok, phone, left));
            return ok;
        }, landed, dest, () =>
        {
            int done = src.Count - left.Count;
            Flash($"{(move ? "Moved" : "Copied")} " + (left.Count > 0 ? $"{done:N0} of {src.Count:N0} items. The other {left.Count:N0} {(left.Count == 1 ? "was" : "were")} skipped"
                : src.Count == 1 ? "“" + Path.GetFileName(src[0].TrimEnd('\\')) + "”" : $"{src.Count:N0} items"));
            if (fresh.Count == 0 || allCount) return;   // nothing on a phone can be undone from here   // "keep both" copies got new names we can't know
            string what = (fresh.Count == 1 ? Path.GetFileName(fresh[0].To) : $"{fresh.Count} items");
            if (move)
                PushUndo("move of " + what, owner =>
                {
                    // a\report.txt and b\report.txt moved into one folder land on ONE name (the second replaced the first, or got a new name we can't know).
                    // Such a name goes back only to the source it provably came from (same size and time); if that isn't certain it stays where it is.
                    var (back, left) = PlanMoveBack(fresh);
                    bool ok = back.GroupBy(x => Path.GetDirectoryName(x.From)!).All(g => ShellOps.Move(g.Select(x => x.To).ToList(), g.Key, owner));
                    if (ok && left > 0) ShellOps.LastError = $"Put back {back.Count:N0} of {back.Count + left:N0}. The others were replaced, renamed or already moved, so they stay where they are";
                    return ok && left == 0;
                });
            else
                PushUndo("copy of " + what, owner => { var del = fresh.Select(x => x.To).Distinct(StringComparer.OrdinalIgnoreCase).Where(Exists).ToList(); return del.Count == 0 || ShellOps.Delete(del, owner); });
        });
    }

    /// Which items did not really get there. Moved = gone from where it was. Copied = it is at the destination and is either new there, the same as the source, or a folder.
    internal static List<string> NotLanded(IReadOnlyList<(string From, string To, bool Fresh)> items, bool move)
    {
        var shared = items.GroupBy(x => x.To, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);   // two items landing on one name: "new there" proves nothing
        return items.Where(x => move ? Exists(x.From) : !(Exists(x.To) && (x.Fresh && !shared.Contains(x.To) || Directory.Exists(x.From) || Sig(x.From) == Sig(x.To)))).Select(x => x.From).ToList();
    }

    /// After a cut was pasted: the clipboard keeps only what is still waiting to be moved. Left alone when something else is on it by now.
    private void KeepCut(IList<string> src, bool ok, bool phone, List<string> left)
    {
        if (ShellOps.ReadClipboard() is not { Cut: true } now || !now.Paths.SequenceEqual(src, StringComparer.OrdinalIgnoreCase)) return;
        if (!ok && (phone || left.Count == src.Count)) return;   // stopped before anything moved: the cut survives as it was
        try { if (left.Count == 0) Clipboard.Clear(); else ShellOps.SetClipboard(left, cut: true); } catch { }
        SyncCut();
    }

    private void UndoRename(string from, string to) => PushUndo("rename", _ =>
    {
        if (!Exists(to) || (Exists(from) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))) return false;
        if (Directory.Exists(to)) Directory.Move(to, from); else File.Move(to, from);
        return true;
    });

    private void UndoNew(string path) => PushUndo("new " + Path.GetFileName(path), owner => !Exists(path) || ShellOps.Delete(new[] { path }, owner));

    /// Folders sent by a later launch (double-click on the desktop, Win+E...): each becomes a tab here, and the window comes to the front.
    public void OpenFromOutside(List<string> paths)
    {
        if (paths.Count > 0 && paths[0].StartsWith("--set ")) { foreach (var p in paths) if (p.StartsWith("--set ")) ApplySetting(p[6..]); return; }   // the Desk settings window (DeskBar) changed a DeskDrawer setting
        if (paths is ["--quit"]) { App.Quitting = true; Close(); Application.Current.Shutdown(); return; }   // Shutdown too: a hidden helper window (the dialog button, the picker) would keep the process, and the exe locked, after Close()   // Setup is replacing or removing this copy
        if (App.Background) EndWarmUp();   // asked for before the sign-in warm-up finished
        if (!IsVisible) Wake(paths);   // waking from the background: the folders asked for, or the last session
        else foreach (var p in paths)
        {
            if (!IsVirtual(p) && Reach.File(p) && Path.GetDirectoryName(p) is { } dir) { NewTab(dir); _tab.SelectAfterLoad.Add(p); }   // a file: its folder, the file selected
            else if (IsVirtual(p) || Reach.Dir(p)) NewTab(p);
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); Topmost = true; Topmost = false; Focus();
    }

    /// What a Save / Open dialog's "DeskDrawer folders" button offers: the open tabs (this one first), then the pinned folders.
    public List<string> FoldersToOffer()
    {
        var list = new List<string>();
        foreach (var p in new[] { _tab.Current }.Concat(_tabs.Select(t => t.Current)).Concat(_pinned))
            if (p != null && !IsVirtual(p) && Reach.Dir(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p);
        return list;
    }

    /// Ctrl+N: another DeskDrawer window on the same folder.
    private void OpenNewWindow(string? at = null, string extra = "")
    {
        string here = at ?? _tab.Current ?? ""; if (here.EndsWith('\\')) here += ".";   // "C:\" would escape the closing quote
        try { if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe, "--new-window \"" + here + "\" " + extra) { UseShellExecute = false }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "DeskDrawer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
