using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DeskDrawer;

/// Ctrl+Z: takes back the last rename, move, copy or new item. Only what DeskDrawer itself did, and only while it is still safe to: a move goes back
/// only if nothing has taken the old name since, a copy is undone by sending the copies (never the originals) to the Recycle Bin.
public partial class MainWindow
{
    internal sealed record UndoStep(string Label, Func<IntPtr, bool> Run, Func<List<string>>? Removes = null, Func<IntPtr, bool>? Redo = null);   // Removes: a step that takes away what is listed (a copy, a new item)
    private readonly List<UndoStep> _undo = new();

    internal void PushUndo(string label, Func<IntPtr, bool> run, Func<IntPtr, bool>? redo = null) => PushUndo(new UndoStep(label, run, Redo: redo));
    private void PushUndo(UndoStep step) { NewAction(); _undo.Add(step); if (_undo.Count > 50) _undo.RemoveAt(0); }
    private bool _stepping;   // an Undo or Redo is still running: another beside it would run out of order (or redo an older step)
    private int _actions;   // counts what was newly done, so an Undo that ends after it is not offered to Redo
    private void NewAction() { _redo.Clear(); _actions++; }
    private bool StillStepping() { if (_stepping || _phoneBusy > 0) Flash(_stepping ? "Still working on the last one" : "The phone is still working on it"); return _stepping || _phoneBusy > 0; }

    private void Undo()
    {
        if (StillStepping()) return;
        if (_undo.Count == 0) { Flash("Nothing to undo"); return; }
        var u = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        var h = Hwnd; var run = u.Run; var step = u;
        if (u.Removes != null)
        {   // on a USB drive, network folder or phone this deletes for good: ask first. An empty new folder or file is nothing to lose
            var gone = u.Removes(); bool forGood = gone.Any(p => !ShellOps.CanRecycle(p));
            if (forGood && !gone.All(IsEmpty) && !SureForGood(gone.Count == 1 ? "“" + Path.GetFileName(gone[0]) + "”" : $"{gone.Count:N0} items")) { _undo.Add(step); Flash("Nothing was deleted"); return; }
            run = o => gone.Count == 0 || ShellOps.Delete(gone, o, forGood, alreadyAsked: forGood);
            // Redo brings back only what went to the Recycle Bin
            u = u with { Redo = forGood ? _ => Refuse("Not redone: Undo deleted it for good") : _ => BringBack(gone, ShellOps.RestoreFromRecycleBin) };
        }
        int before = _actions; _stepping = true; bool saidNo = false;
        RunOp(() =>
        {
            ShellOps.Cancelled = false; bool ok = run(h); saidNo = !ok && ShellOps.Cancelled;
            if (!ok && !saidNo && ShellOps.LastError == null) ShellOps.LastError = "Couldn't undo the " + u.Label + ". It may have been changed or emptied from the Recycle Bin since";   // never end silently: the message used to be stale or empty
            return ok;
        }, null, null, () => { if (before == _actions) _redo.Add(u); Flash("Undid " + u.Label); }, ended: () => { _stepping = false; if (saidNo && before == _actions) _undo.Add(step); });
    }

    private static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
    private static bool IsEmpty(string p) { try { return Directory.Exists(p) ? !Directory.EnumerateFileSystemEntries(p).Any() : new FileInfo(p).Length == 0; } catch { return false; } }
    private void PushTakeAway(string label, Func<List<string>> removes) => PushUndo(new UndoStep(label, _ => true, removes));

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
    private void Transfer(IList<string> src, string dest, bool move, bool sameFolder, bool fromClipboard = false, IDisposable? moving = null)
    {
        var h = Hwnd;
        var landed = src.Select(p => Path.Combine(dest, Path.GetFileName(p.TrimEnd('\\')))).ToList();
        // only items that did not exist at the destination before can be undone safely (anything else was replaced or renamed by the shell)
        // (Sig = what the item looked like before: told apart again later when several items with the same name land on one name)
        var fresh = src.Select((p, i) => (From: p, To: landed[i], Sig: Sig(p))).Where(x => !Exists(x.To)).ToList();
        bool phone = Mtp.Is(dest) || src.Any(Mtp.Is), allCount = phone || (!move && sameFolder);   // nothing to check: a phone has no paths to ask, "keep both" copies have new names
        var left = new List<string>();   // what did not move / arrive (skipped, or the job was stopped)
        uint clipboard = ShellOps.ClipboardNumber;   // as the paste just read it
        RunOp(() =>
        {
            bool posted = false;
            try
            {
                var had = !move && !allCount && fresh.Count < src.Count ? FilesIn(dest) : null;   // a name is taken: Windows may ask, and "keep both" copies under another one
                bool ok = move ? ShellOps.Move(src, dest, h) : ShellOps.Copy(src, dest, h, keepBothOnCollision: sameFolder);
                if (!allCount) left = NotLanded(src.Select((p, i) => (p, landed[i], fresh.Any(x => x.From == p))).ToList(), move, had == null ? null : FilesIn(dest).Except(had).ToList());
                if (fromClipboard && move) { Dispatcher.BeginInvoke(() => KeepCut(src, ok, phone, left, clipboard, moving)); posted = true; }
                return ok;
            }
            finally { if (!posted) moving?.Dispose(); }
        }, landed, dest, () =>
        {
            int done = src.Count - left.Count;
            Flash($"{(move ? "Moved" : "Copied")} " + (left.Count > 0 ? $"{done:N0} of {src.Count:N0} items. The other {left.Count:N0} {(left.Count == 1 ? "was" : "were")} skipped"
                : src.Count == 1 ? "“" + Path.GetFileName(src[0].TrimEnd('\\')) + "”" : $"{src.Count:N0} items"));
            if (fresh.Count == 0 || allCount) return;   // nothing on a phone can be undone from here   // "keep both" copies got new names we can't know
            string what = (fresh.Count == 1 ? Path.GetFileName(fresh[0].To) : $"{fresh.Count} items");
            if (move)
            {
                var putBack = new List<(string From, string To)>();
                PushUndo("move of " + what, owner =>
                {
                    // a\report.txt and b\report.txt moved into one folder land on ONE name (the second replaced the first, or got a new name we can't know).
                    // Such a name goes back only to the source it provably came from (same size and time); if that isn't certain it stays where it is.
                    var (back, left) = PlanMoveBack(fresh);
                    putBack = back;
                    bool ok = back.GroupBy(x => Path.GetDirectoryName(x.From)!).All(g => ShellOps.Move(g.Select(x => x.To).ToList(), g.Key, owner));
                    if (ok && left > 0) ShellOps.LastError = $"Put back {back.Count:N0} of {back.Count + left:N0}. The others were replaced, renamed or already moved, so they stay where they are";
                    return ok && left == 0;
                }, owner => MoveAgain(putBack, (from, to) => ShellOps.Move(from, to, owner)));
            }
            else
                PushTakeAway("copy of " + what, () => fresh.Select(x => x.To).Distinct(StringComparer.OrdinalIgnoreCase).Where(Exists).ToList());
        });
    }

    private static string[] FilesIn(string dir) { try { return Directory.GetFiles(dir); } catch { return Array.Empty<string>(); } }

    /// Which items did not really get there. Moved = gone from where it was. Copied = it is at the destination and is either new there, the same as the source, or a folder.
    internal static List<string> NotLanded(IReadOnlyList<(string From, string To, bool Fresh)> items, bool move, IReadOnlyList<string>? appeared = null)
    {
        var shared = items.GroupBy(x => x.To, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);   // two items landing on one name: "new there" proves nothing
        // appeared = files that are new in the destination: one under another name with a source's size and time is its "keep both" copy
        var names = items.Select(x => x.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renamed = (appeared ?? Array.Empty<string>()).Where(p => !names.Contains(p)).Select(Sig).ToList();
        bool Landed((string From, string To, bool Fresh) x) => Exists(x.To) && (x.Fresh && !shared.Contains(x.To) || Directory.Exists(x.From) || Sig(x.From) == Sig(x.To)) || Sig(x.From) is { } sig && renamed.Remove(sig);
        return items.Where(x => move ? Exists(x.From) : !Landed(x)).Select(x => x.From).ToList();
    }

    /// After a cut was pasted: the clipboard keeps only what is still waiting to be moved. Left alone when something else is on it by now.
    /// Another program may have the clipboard open just then, so it tries again for some seconds; the claim is held until then, so a second Ctrl+V can't start the move again.
    private async void KeepCut(IList<string> src, bool ok, bool phone, List<string> left, uint number, IDisposable? claim)
    {
        using var held = claim;
        if (!ok && (phone || left.Count == src.Count)) return;   // stopped before anything moved: the cut survives as it was
        for (int wait = 100; wait <= 6400; wait *= 2)
        {
            if (ShellOps.ClipboardNumber != number)   // written to since the paste read it: only our own cut is ours to change
            {
                var now = ShellOps.ReadClipboard();
                if (now == null && ShellOps.ClipboardHasFiles) { await Task.Delay(wait); continue; }   // open in another program: can't tell yet
                if (now is not { Cut: true } c || !c.Paths.SequenceEqual(src, StringComparer.OrdinalIgnoreCase)) return;
            }
            try { if (left.Count == 0) ShellOps.Put(null); else ShellOps.SetClipboard(left, cut: true); }
            catch { await Task.Delay(wait); continue; }
            SyncCut(); return;
        }
    }

    private void UndoRename(string from, string to) => PushUndo("rename", _ =>
    {
        if (!Exists(to) || (Exists(from) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))) return false;
        if (Directory.Exists(to)) Directory.Move(to, from); else File.Move(to, from);
        return true;
    }, _ =>
    {
        if (!Exists(from) || (Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))) return Refuse("Not redone: the file moved, or the new name is taken");
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return true;
    });

    private void UndoNew(string path) => PushTakeAway("new " + Path.GetFileName(path), () => Exists(path) ? new List<string> { path } : new List<string>());

    /// Folders sent by a later launch (double-click on the desktop, Win+E...): each becomes a tab here, and the window comes to the front.
    public void OpenFromOutside(List<string> paths)
    {
        if (paths.Count > 0 && paths[0].StartsWith("--set ")) { foreach (var p in paths) if (p.StartsWith("--set ")) ApplySetting(p[6..]); return; }   // the Desk settings window (DeskBar) changed a DeskDrawer setting
        if (paths is ["--quit"]) { App.QuitWhenIdle(); return; }   // Setup is replacing or removing this copy
        if (paths.Count > 0 && paths[0].StartsWith("--phone ")) { var dirs = paths.Select(p => p[8..]).ToHashSet(StringComparer.OrdinalIgnoreCase); ResumePhoneEdits(PhoneEdit.Known().Where(k => dirs.Contains(k.Dir))); return; }   // a second window closed: its phone copies are watched here now
        if (_closeWhenIdle) { _closeWhenIdle = false; Show(); }   // asked for again while it waited for a copy to end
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

    /// A trailing backslash is doubled, or "C:\" would escape the closing quote. (It used to get a "." added, which a disk view took literally.)
    internal static string NewWindowArgs(string here, string extra) => "--new-window \"" + here + (here.EndsWith('\\') ? "\\" : "") + "\" " + extra;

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
        try { if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe, NewWindowArgs(at ?? _tab.Current ?? "", extra)) { UseShellExecute = false }); }
        catch (Exception ex) { JobWindow.Warn(this, ex.Message); }
    }
}
