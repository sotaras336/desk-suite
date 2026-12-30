using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DeskDrawer;

/// "Use DeskDrawer for other apps' Open and Save windows" (off by default). When another app opens a Save / Open dialog, that dialog is hidden, DeskDrawer's own picker
/// (MainWindow) opens in its place, and the answer is typed into the hidden dialog's file-name box and its Open / Save button is pressed: the app gets exactly what it
/// would have got from Windows' dialog. Anything unusual (no file-name box, a folder picker, an error) leaves the normal dialog on screen.
public static partial class DialogSwitch
{
    private static bool _takeOver;
    public static bool TakeOver { get => _takeOver; set { _takeOver = value; if (value) { StartEarly(); After(8000, () => { if (_takeOver) MainWindow.PrewarmPicker(); }); } else StopEarly(); } }
    private static readonly HashSet<IntPtr> Taken = new();   // dialogs already handled once: never taken over twice
    private static readonly Dictionary<IntPtr, Mutex> Owned = new();   // one named lock per dialog: with two DeskDrawers running (a trial and the installed one) only one answers
    private static MainWindow? _picker;
    private static readonly Dictionary<IntPtr, string> LastIn = new();   // app window -> folder its last Save / Open went to: the next dialog from that same window starts there
    private static Dictionary<string, string>? _lastApp;   // app (exe name) -> folder its last Save / Open went to; kept in picker-last.txt, so it survives restarts and covers dialogs with no owner window
    private static readonly string LastFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "picker-last.txt");
    private static readonly Dictionary<string, (string[] Types, int Index)> LastTypes = new();   // app + open/save -> the file types its last dialog had: shown at once next time, then checked
    private static readonly Dictionary<IntPtr, string> EarlyName = new();   // the file name, read while the dialog was still being built: it answers quickly then
    private static Dictionary<string, string> LastApp()
    {
        if (_lastApp != null) return _lastApp;
        _lastApp = new(StringComparer.OrdinalIgnoreCase);
        try { foreach (var l in File.ReadAllLines(LastFile)) { int t = l.IndexOf('\t'); if (t > 0) _lastApp[l[..t]] = l[(t + 1)..]; } } catch { }
        return _lastApp;
    }
    private static string AppKey(IntPtr dlg) { try { GetWindowThreadProcessId(dlg, out uint pid); using var pr = System.Diagnostics.Process.GetProcessById((int)pid); return pr.ProcessName; } catch { return ""; } }
    private static void RememberApp(string app, string dir)
    {
        if (app.Length == 0 || dir.Length == 0) return;
        var m = LastApp(); m[app] = dir;
        try { Directory.CreateDirectory(Path.GetDirectoryName(LastFile)!); File.WriteAllLines(LastFile, m.Select(k => k.Key + "\t" + k.Value)); } catch { }
    }
    private static readonly HashSet<IntPtr> LeftAlone = new();   // dialogs that stayed on screen as Windows' own (the picker was busy with another): you may have used them already

    private static bool TryTakeOver(IntPtr dlg)
    {
        foreach (var h in Taken.Where(h => !IsWindow(h)).ToList()) { Taken.Remove(h); Faded.Remove(h); if (Owned.Remove(h, out var old)) old.Dispose(); }
        LeftAlone.RemoveWhere(h => !IsWindow(h));
        if (Taken.Contains(dlg)) return false;
        if (_picker != null) { LeftAlone.Add(dlg); Miss(dlg, "left to Windows: another picker is still open (or being put away)"); return false; }
        if (HasAppButton(dlg)) { Miss(dlg, "left to Windows: the app has its own button in this window"); return false; }
        var mx = new Mutex(true, "Local\\DeskDrawerPicker" + dlg.ToInt64(), out bool mine);
        if (!mine) { mx.Dispose(); Miss(dlg, "left alone: another DeskDrawer already has this dialog"); return false; }   // another DeskDrawer already took this one
        Owned[dlg] = mx; Taken.Add(dlg);
        MainWindow? p = null;
        try
        {
            foreach (var w in LastIn.Keys.Where(w => !IsWindow(w)).ToList()) LastIn.Remove(w);
            IntPtr owner = GetWindow(dlg, 4 /*GW_OWNER*/);
            // Where the picker starts: always somewhere the dialog itself points to, never where your DeskDrawer window happens to be. It used to fall back to DeskDrawer's
            // open tab whenever the dialog's folder could not be read, and it can't be for Downloads, Documents, Desktop... (the address bar shows only their name).
            // So with several Save As waiting, browsing elsewhere in DeskDrawer moved the next one, and files were saved in the wrong place.
            bool used = LeftAlone.Remove(dlg);   // it was on screen as Windows' own dialog: it starts where you left it
            string fallback = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            // Order: where this very window last saved / opened, then where this app last did (also for dialogs with no owner window, and after a restart), then the dialog's own
            // folder, then Documents. The dialog's own folder is often unreadable for the first 100 ms (Chrome), so a remembered folder also keeps the picker from opening in Documents and jumping.
            string app = AppKey(dlg);
            string remembered = owner != IntPtr.Zero && LastIn.TryGetValue(owner, out var last) && Reach.Dir(last) ? last : LastApp().TryGetValue(app, out var la) && Reach.Dir(la) ? la : "";
            // The start folder is then known without asking the dialog, so the picker is shown at once and the dialog read beside it: a dialog that has only just
            // appeared is busy. Its file types and the app's own controls arrive a moment later, into room kept for them; Open / Save waits for them (PickReady).
            // Its address bar is not asked at all: it alone took 0.1-0.3 s to answer, and only says which folder the dialog is in.
            bool early = !used && remembered.Length > 0;
            string kind = app + (IsSavePick(dlg) ? "|save" : "|open");
            EarlyName.Remove(dlg, out var soon);
            var was = early && LastTypes.TryGetValue(kind, out var lt) ? lt : (Types: Array.Empty<string>(), Index: -1);
            (string Folder, string Name, string Button, string[] Patterns, string Title, string[] Types, int TypeIndex) d = early
                ? ("", soon ?? "", IsSavePick(dlg) ? "Save" : "Open", Array.Empty<string>(), CaptionOf(dlg), was.Types, was.Index) : Describe(dlg);
            string here = early ? "" : FolderPathOf(d.Folder); bool own = !early && Reach.Dir(here);
            string start = used && own ? here : remembered.Length > 0 ? remembered : own ? here : fallback;
            GetWindowRect(dlg, out var r);
            var sw0 = System.Diagnostics.Stopwatch.StartNew();
            p = MainWindow.ForPick(start, d.Name, d.Button, d.Types, d.TypeIndex, d.Title, r.Left, r.Top, r.Right, r.Bottom, IsFolderPick(dlg), IsSavePick(dlg), IsOldStyle(dlg));
            _picker = p; p.PickFor(AppNameOf(dlg));
            p.OnAnswer = pw => Answer(dlg, pw);
            long built = sw0.ElapsedMilliseconds;
            // The picker is shown and made the active window FIRST, and only then is the dialog hidden. Hiding the dialog while it was still the active window made Windows pick
            // another window to activate (the app that asked is disabled while its dialog is open): some other app jumped in front of it and the picker lost the keyboard.
            bool extras = HasExtras(dlg);
            if (early) p.PickExpect(extras); else if (extras) p.PickHold();
            p.PickShow();
            FadeOut(dlg); Guard(dlg);   // see-through as well: an app that shows its dialog again (Word, WinForms) can no longer flash it
            // Put away once everything has been read from it: Windows' accessibility tree leaves parts of a hidden window out. Until then it is see-through.
            bool stowed = false;
            void Stow() { if (stowed || _picker != p || p.PickAnswered) return; stowed = true; if (IsWindow(dlg)) ShowWindow(dlg, 0 /*SW_HIDE*/); KeepHidden(dlg, p); }   // gone meanwhile: KeepHidden closes the picker
            void Done() { if (_picker == p && !p.PickAnswered) p.PickReady(); Stow(); }   // all of it is in
            void Rest()
            {
                LastTypes[kind] = (d.Types, d.TypeIndex);
                Action many = !p.PickIsSave && !p.PickIsFolder ? () => ReadMany(dlg, p, 0, Done) : Done;
                if (extras) ReadApp(dlg, p, many); else many();
                Note(dlg, $"start folder: \"{start}\" (dialog shows \"{d.Folder}\" = \"{here}\", readable {own}, remembered \"{remembered}\", owner {owner})");
                LateName(dlg, p, d.Name, 0); if (!early && start == fallback && !own) LateFolder(dlg, p, start, 0);
            }
            After(early ? 6000 : 3000, Stow);   // an app slow to answer: put away regardless
            if (!early) Rest();
            else Off(() => Describe(dlg, address: false), got =>
            {
                if (_picker != p || p.PickAnswered) return;
                if (got.Button == null) { Miss(dlg, "the dialog could not be read"); _picker = null; p.OnAnswer = null; p.FinishPick(); Reveal(dlg); Released(dlg); return; }
                d = got;
                p.PickFill(d.Name, d.Button, d.Title, d.Types, d.TypeIndex);
                Rest();
            });
            p.Dispatcher.BeginInvoke(() => Note(dlg, $"taken over, picker ready in {built} ms, drawn after {sw0.ElapsedMilliseconds} ms"), System.Windows.Threading.DispatcherPriority.ContextIdle);
            return true;
        }
        catch (Exception ex) { _picker = null; try { if (p != null) { p.OnAnswer = null; p.FinishPick(); } } catch { } Miss(dlg, "the picker could not open: " + ex.Message);   // a picker already on screen goes away with it, not left open (Topmost) over the dialog that comes back
             Reveal(dlg); Released(dlg); return false; }
    }

    /// The picker was answered (or cancelled). Order matters, and getting it wrong is what hid the app: the answer goes into the dialog while the picker still owns the
    /// foreground (it is only moved off screen), then we wait until the dialog is really gone, hand the foreground to the app that asked, and only then close the picker.
    /// Closing first let Windows give the foreground to whatever window was next, and the app dropped behind it.
    private static void Answer(IntPtr dlg, MainWindow pw)
    {
        try { AnswerNow(dlg, pw); }
        catch (Exception ex) { _answering = IntPtr.Zero; Miss(dlg, "answering failed: " + ex.Message); try { pw.FinishPick(); } catch { } _picker = null; Reveal(dlg); Released(dlg); }   // whatever went wrong, the app's own dialog comes back
    }

    private static void AnswerNow(IntPtr dlg, MainWindow pw)
    {
        // _picker stays set until the picker is really put away (below): clearing it here let a dialog that showed up in the next 2.4 s start a second picker while this one still held the foreground
        IntPtr owner = IsWindow(dlg) ? GetWindow(dlg, 4 /*GW_OWNER*/) : IntPtr.Zero;
        if (!IsWindow(dlg)) { Released(dlg); pw.FinishPick(); _picker = null; return; }
        if (pw.Result is { Count: > 0 } paths)
        {
            string went = pw.PickIsFolder ? paths[0] : Path.GetDirectoryName(paths[0]) ?? "";
            if (owner != IntPtr.Zero) LastIn[owner] = went;
            RememberApp(AppKey(dlg), went);
            bool save = pw.PickMayAsk;
            if (save) _answering = dlg;   // what it asks now is made see-through as it is created, and asked in the picker
            Fill(dlg, paths, pw.TypeIndex, follow: false, folder: pw.PickIsFolder, extras: pw.PickExtraValues(), post: save);
        }
        else PressCancel(dlg);
        Wait(dlg, owner, pw);
    }

    private static IntPtr _answering;   // the Save dialog that has been given its answer and may ask something

    private static void Wait(IntPtr dlg, IntPtr owner, MainWindow pw) => WaitGone(dlg, owner, 0,
        gone: () => { _answering = IntPtr.Zero; Released(dlg); BringBack(owner); pw.FinishPick(); _picker = null; },
        still: () => { Miss(dlg, HasPrompt(dlg) ? "answered; the app asked something the picker can't: its own dialog is shown again" : "answered, but the dialog was still there after 2.4 s and nothing was asked: it is shown again"); GiveBack(dlg, pw); },
        asked: q => Ask(dlg, q, owner, pw));

    /// The app's own dialog comes back (with whatever it has to say).
    private static void GiveBack(IntPtr dlg, MainWindow pw) { _answering = IntPtr.Zero; pw.FinishPick(); _picker = null; Reveal(dlg); Released(dlg); SetForegroundWindow(dlg); }

    /// "report.txt already exists. Replace it?" and the like: asked in the picker, with the dialog's own words and buttons, and the answer pressed on the
    /// app's (see-through) question. Windows' Save window never comes on screen.
    private static void Ask(IntPtr dlg, IntPtr q, IntPtr owner, MainWindow pw) => Off(() => ReadPrompt(q), info =>
    {
        if (!IsWindow(q)) { Wait(dlg, owner, pw); return; }
        if (info == null || info.Text.Length == 0 || info.Buttons.Length is < 1 or > 3) { Miss(dlg, "a question the picker can't ask: the dialog is shown again"); GiveBack(dlg, pw); return; }
        Note(dlg, $"asking in the picker: \"{info.Text}\"");
        pw.PickAsk(info.Text, info.Labels, i => Off(() => Describe(dlg).Folder, before =>
        {
            if (!IsWindow(q)) return;
            PostMessage(info.Buttons[i], 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero);
            Answered(dlg, q, owner, pw, i < info.Buttons.Length - 1, before ?? "", Environment.TickCount64, 0);
        }));
        _asked = q; Watch(dlg, q, pw);
    });
    private static IntPtr _asked;   // the question in the picker now

    /// While the question is up: the app may close it, or its whole dialog, by itself.
    private static void Watch(IntPtr dlg, IntPtr q, MainWindow pw) => After(200, () =>
    {
        if (_picker != pw || !pw.PickAsking || q != _asked) return;   // a later question has its own watch
        if (IsWindow(q) && IsWindow(dlg)) { Watch(dlg, q, pw); return; }
        _answering = IntPtr.Zero;
        if (IsWindow(dlg)) { pw.PickAgain(); KeepHidden(dlg, pw); }
        else { Released(dlg); pw.FinishPick(); _picker = null; }
    });

    /// A button of the question was pressed. Then the dialog goes too, asks the next thing, or stays. An app may take seconds over a "yes" before any of that
    /// (it works without answering, then asks again): going back to the name row at once let that next question come up as Windows' own. So the time only
    /// counts while the dialog's thread answers, and after a "yes" it gets a second and a half of that.
    private static void Answered(IntPtr dlg, IntPtr q, IntPtr owner, MainWindow pw, bool yes, string before, long began, long quiet) => After(50, () =>
    {
        Off(() => Listening(dlg), alive =>
        {
            if (_picker != pw) return;
            long now = Environment.TickCount64;
            if (!IsWindow(dlg)) { _answering = IntPtr.Zero; Released(dlg); BringBack(owner); pw.FinishPick(); _picker = null; return; }
            IntPtr next = PromptOf(dlg);
            if (next != IntPtr.Zero && next != q) { Ask(dlg, next, owner, pw); return; }
            if (!alive || next == q) quiet = 0; else if (quiet == 0) quiet = now;
            if (quiet != 0 && now - quiet >= (yes ? 1500 : 150))
            {
                _answering = IntPtr.Zero; pw.PickAgain(); KeepHidden(dlg, pw);
                // "Save in Documents instead?": the dialog went there, so the picker does too
                Off(() => Describe(dlg).Folder, shown =>
                {
                    if (_picker != pw || shown == null || shown == before) return;
                    Off(() => { string f = FolderPathOf(shown); return Reach.Dir(f) ? f : ""; }, f => { if (_picker == pw && f.Length > 0) pw.PickFollow(f); });
                });
                return;
            }
            if (now - began > (next == q && alive ? 6000 : 30000)) { Miss(dlg, "the app's question did not close, or the app stopped answering: its own dialog is shown"); GiveBack(dlg, pw); return; }
            Answered(dlg, q, owner, pw, yes, before, began, quiet);
        });
    });

    /// Is the dialog's thread taking messages (and not busy with what was just answered)?
    private static bool Listening(IntPtr dlg) => SendMessageTimeout(dlg, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 200, out _) != IntPtr.Zero;

    /// Gone = the window is destroyed, or the app that owns it is usable again (its modal loop ended). A Save that puts up a question goes to asked(); still there at the limit = still().
    private static void WaitGone(IntPtr dlg, IntPtr owner, int n, Action gone, Action still, Action<IntPtr> asked) => After(30, () =>
    {
        IntPtr q;
        if (!IsWindow(dlg) || (n > 3 && owner != IntPtr.Zero && IsWindowEnabled(owner) && !IsWindowVisible(dlg))) gone();
        else if (_answering == dlg && (q = PromptOf(dlg)) != IntPtr.Zero) asked(q);
        else if (n >= (_answering == dlg ? 200 : 80)) still();   // a Save that asks nothing and is just slow gets 6 s before Windows' dialog is shown
        else WaitGone(dlg, owner, n + 1, gone, still, asked);
    });

    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);

    /// The app is asking something ("replace this file?", "bad name"): the visible message box owned by the dialog.
    private static IntPtr PromptOf(IntPtr dlg) { IntPtr found = IntPtr.Zero; EnumWindows((h, _) => { if (IsWindowVisible(h) && GetWindow(h, 4) == dlg && ClassOf(h) == "#32770") { found = h; return false; } return true; }, IntPtr.Zero); return found; }
    private static bool HasPrompt(IntPtr dlg) => PromptOf(dlg) != IntPtr.Zero;

    /// The dialog is taken over the moment it appears, often before the app has put the file name in it (Chrome, Office and WinForms fill it in a moment later):
    /// the picker then opened with an empty name. For two seconds the hidden dialog's name box is read again, and a name that turns up is put in the picker,
    /// unless you have already typed or picked something there yourself.
    private static void LateName(IntPtr dlg, MainWindow pw, string shown, int n) => After(n == 0 ? 60 : 100, () =>
    {
        if (_picker != pw || !IsWindow(dlg) || n >= 20) return;
        Off(() => { IntPtr edit = FindNameBox(dlg); return edit == IntPtr.Zero ? "" : TextOf(edit); }, now =>   // reading another app's window can take a second: not on the picker's thread
        {
            if (_picker != pw || !IsWindow(dlg)) return;
            if (now.Length > 0 && now != shown) { if (pw.PickLateName(shown, now)) Note(dlg, $"the app filled in the name {(n + 1) * 100} ms after the dialog appeared"); return; }
            LateName(dlg, pw, shown, n + 1);
        });
    });

    /// The app's own controls. The picker stays cloaked until they are in it, so they never pop in.
    private static void ReadApp(IntPtr dlg, MainWindow pw, Action then) => Off(() => ReadExtras(dlg), list =>
    {
        if (_picker != pw) return;
        if (list is { Count: > 0 } && !pw.PickAnswered) pw.PickExtras(list);
        pw.PickRelease(); then();
    });

    /// One file or several? The list may fill a moment after the dialog shows: asked again for up to two seconds.
    private static void ReadMany(IntPtr dlg, MainWindow pw, int n, Action then) => Off(() => TakesSeveral(dlg), many =>
    {
        if (_picker != pw || !IsWindow(dlg)) { then(); return; }
        if (many is { } m) { pw.PickMany(m); Note(dlg, m ? "takes several files" : "takes one file"); then(); }
        else if (n < 20) After(100, () => ReadMany(dlg, pw, n + 1, then));
        else { Miss(dlg, "could not tell whether it takes several files"); then(); }
    });

    /// work runs on a pool thread, then() back on the UI thread.
    private static void Off<T>(Func<T> work, Action<T> then)
    {
        var d = Dispatcher.CurrentDispatcher;
        System.Threading.Tasks.Task.Run(() => { T r; try { r = work(); } catch { r = default!; } d.BeginInvoke(() => then(r)); });
    }

    /// Taken over so early that its address bar was still empty: for two seconds it is read again, and the folder that turns up is opened in the picker, unless you have
    /// already gone somewhere else in it yourself.
    private static void LateFolder(IntPtr dlg, MainWindow pw, string openedIn, int n) => After(n == 0 ? 60 : 100, () =>
    {
        if (_picker != pw || !IsWindow(dlg) || n >= 20) return;
        Off(() => { string p = FolderPathOf(Describe(dlg).Folder); return Reach.Dir(p) ? p : ""; }, now =>
        {
            if (_picker != pw || !IsWindow(dlg)) return;
            if (now.Length > 0) { if (pw.PickLateFolder(openedIn, now)) Note(dlg, $"the dialog's folder could be read {(n + 1) * 100} ms after it appeared"); return; }
            LateFolder(dlg, pw, openedIn, n + 1);
        });
    });

    /// The folder the dialog's address bar shows, as a path. Ordinary folders show their path, but Windows' own folders show only their name ("Downloads", "Λήψεις" in Greek,
    /// "Documents" even when OneDrive keeps it): those names are matched against the known folders' display names. "" = not a real folder (This PC, Home, a library...).
    internal static string FolderPathOf(string shown)
    {
        shown = shown.Trim();
        if (shown.Length == 0) return "";
        try { if (Path.IsPathFullyQualified(shown)) return shown; } catch { return ""; }
        var known = new List<string?>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), MainWindow.KnownDownloads(),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        try { known.AddRange(MainWindow.CloudRoots(false).Select(c => c.Path)); } catch { }
        foreach (var f in known)
        {
            if (string.IsNullOrEmpty(f)) continue;
            var fi = new Native.SHFILEINFO(); string shell = "";
            try { if (Native.SHGetFileInfo(f, 0, ref fi, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_DISPLAYNAME) != IntPtr.Zero) shell = fi.szDisplayName ?? ""; } catch { }
            if (string.Equals(shell, shown, StringComparison.CurrentCultureIgnoreCase) || string.Equals(Path.GetFileName(f.TrimEnd('\\')), shown, StringComparison.OrdinalIgnoreCase)) return f;
        }
        return "";
    }

    /// Some apps show their dialog again by themselves (Word does, now and then): while the picker is open it is put away again.
    /// Also: the dialog is gone while its picker is still open (the app closed it, quit, crashed, or was ended in Task Manager): nobody is waiting for an answer, so the
    /// picker closes as a cancel. It used to stay open for good, a picker for an app that no longer existed.
    private static void KeepHidden(IntPtr dlg, MainWindow p) => After(250, () =>
    {
        if (_picker != p || p.PickAnswered) return;   // (answered: the answer is being typed in and the dialog is meant to go away)
        if (!IsWindow(dlg)) { Miss(dlg, "the dialog went away while the picker was open (its app closed it or quit): picker closed"); p.Close(); return; }
        if (IsWindowVisible(dlg)) ShowWindow(dlg, 0); KeepHidden(dlg, p);
    });

    /// Several files from one folder go to the dialog together, in quotes; files from different folders can't be picked together in these dialogs: the first one.
    internal static bool SeveralInOneFolder(List<string> paths) { string dir = Path.GetDirectoryName(paths[0]) ?? ""; return paths.Count > 1 && paths.All(p => string.Equals(Path.GetDirectoryName(p), dir, StringComparison.OrdinalIgnoreCase)); }
    internal static string AnswerText(List<string> paths) => SeveralInOneFolder(paths) ? string.Join(" ", paths.Select(p => "\"" + p + "\"")) : paths[0];

    /// The file patterns inside a file-type name such as "Word Documents (*.docx;*.doc)"; empty = all files.
    public static string[] PatternsOf(string type)
    {
        var m = Regex.Match(type, @"\(([^()]*)\)\s*$");
        string list = m.Success ? m.Groups[1].Value : type.Contains('*') ? type : "";
        var pats = list.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(s => s.Contains('*') || s.Contains('?')).ToList();
        if (pats.Any(s => s == "*.*" || s == "*")) pats.Clear();   // "All files"
        return pats.ToArray();
    }

    /// A dialog that asks for a FOLDER (Select Folder, an app's "upload folder"): its name box has the control id 1152, an Open dialog's 1148 and a Save dialog's 1001. Its button can say anything,
    /// so the label is no help ("Upload" in Chrome-based apps).
    internal static bool IsFolderPick(IntPtr dlg) { bool f = false; EnumChildWindows(dlg, (c, _) => { if (GetDlgCtrlID(c) == 1152 && ClassOf(c) == "Edit") f = true; return !f; }, IntPtr.Zero); return f; }

    /// The older explorer-style dialog (programs with their own additions to it, such as Quartus): it has no modern view.
    internal static bool IsOldStyle(IntPtr dlg) { bool modern = false; EnumChildWindows(dlg, (c, _) => { if (ClassOf(c) == "DUIViewWndClassName") modern = true; return !modern; }, IntPtr.Zero); return !modern; }

    /// A SAVE dialog, by structure: its name box has the control id 1001 (FindNameBox never gives the address bar's). The button's word depends on the language and the app ("Export").
    /// The old-style dialog uses 1148 for both, so there the button's word is all there is (see PickUse).
    internal static bool IsSavePick(IntPtr dlg) => GetDlgCtrlID(FindNameBox(dlg)) == 1001;

    /// What the dialog looks like from outside: the folder it is in, the file name it holds, the label of its default button, its file-type list (and which one is chosen), its title.
    public static (string Folder, string Name, string Button, string[] Patterns, string Title, string[] Types, int TypeIndex) Describe(IntPtr dlg, bool address = true)
    {
        string folder = "", button = ""; IntPtr combo = TypeCombo(dlg); string filter = combo == IntPtr.Zero ? "" : TextOf(combo);   // "file type" box
        EnumChildWindows(dlg, (c, _) =>
        {
            string cls = ClassOf(c);
            if (address && cls == "ToolbarWindow32") { var t = TextOf(c); int i = t.IndexOf(": ", StringComparison.Ordinal); if (i >= 0 && (t.StartsWith("Address", StringComparison.OrdinalIgnoreCase) || ClassOf(GetParent(c)) == "Breadcrumb Parent")) folder = t[(i + 2)..]; }   // the address bar; its label is in the system's language ("Διεύθυνση: ...")
            else if (cls == "Button" && GetDlgCtrlID(c) == 1) button = TextOf(c).Replace("&", "");
            return true;
        }, IntPtr.Zero);
        var edit = FindNameBox(dlg);
        var types = new List<string>(); int index = -1;
        if (combo != IntPtr.Zero)
        {
            int n = (int)SendMessage(combo, 0x0146 /*CB_GETCOUNT*/, IntPtr.Zero, IntPtr.Zero);
            for (int i = 0; i < n && i < 60; i++) { var sb = new StringBuilder(512); SendMessage(combo, 0x0148 /*CB_GETLBTEXT*/, (IntPtr)i, sb); if (sb.Length > 0) types.Add(sb.ToString()); }
            index = (int)SendMessage(combo, 0x0147 /*CB_GETCURSEL*/, IntPtr.Zero, IntPtr.Zero);
            if (types.Count != n) { types.Clear(); index = -1; }   // an item with no text: don't guess
        }
        if (types.Count == 0 && filter.Length > 0) { types.Add(filter); index = 0; }
        if (index < 0 || index >= types.Count) index = types.Count > 0 ? 0 : -1;
        return (folder, edit == IntPtr.Zero ? "" : TextOf(edit), button, index >= 0 ? PatternsOf(types[index]) : Array.Empty<string>(), address ? TextOf(dlg) : CaptionOf(dlg), types.ToArray(), index);
    }

    /// Chooses a file type in the dialog's own list, as if it had been picked there (a Save dialog uses it to decide the extension).
    private static void SetType(IntPtr dlg, int index)
    {
        IntPtr combo = TypeCombo(dlg);
        if (combo == IntPtr.Zero || (int)SendMessage(combo, 0x0147, IntPtr.Zero, IntPtr.Zero) == index) return;
        Choose(combo, index);
    }

    /// Types the answer into the dialog and presses its default button. Several files in one folder: quoted full paths.
    internal static void Fill(IntPtr dlg, List<string> paths, int typeIndex = -1, bool follow = true, bool folder = false, List<Extra>? extras = null, bool post = false)
    {
        IntPtr edit = FindNameBox(dlg), owner = GetWindow(dlg, 4 /*GW_OWNER*/);
        if (edit == IntPtr.Zero) { Miss(dlg, "answer dropped: the dialog has no file-name box any more; its own dialog is shown again"); Reveal(dlg); return; }
        IntPtr ok = IntPtr.Zero;
        EnumChildWindows(dlg, (c, _) => { if (ClassOf(c) == "Button" && GetDlgCtrlID(c) == 1) { ok = c; return false; } return true; }, IntPtr.Zero);
        if (typeIndex >= 0) SetType(dlg, typeIndex);
        if (extras != null) WriteExtras(extras);
        void Press(string text)
        {
            if (!IsWindow(edit)) return;
            SendMessage(edit, 0x000C /*WM_SETTEXT*/, IntPtr.Zero, text);
            if (post) PostMessage(dlg, 0x0111 /*WM_COMMAND*/, ok != IntPtr.Zero ? (IntPtr)GetDlgCtrlID(ok) : (IntPtr)1, ok);   // Save may stop to ask something: never waited for
            else if (ok != IntPtr.Zero) SendMessage(ok, 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero); else SendMessage(dlg, 0x0111 /*WM_COMMAND*/, (IntPtr)1, IntPtr.Zero);
        }
        bool several = SeveralInOneFolder(paths);
        string shownBefore = folder ? Describe(dlg).Folder : "";
        Press(AnswerText(paths));
        // (it used to press again after a fixed 350 ms: on a slow folder that was before the dialog had gone there, and it chose the folder it was still in)
        if (folder) WhenIn(dlg, paths[0], shownBefore, 0, () => { if (IsWindow(dlg)) Press(""); });   // a folder picker opens a typed folder instead of choosing it: pressed again with an empty name, it chooses the folder it is in
        // still there a moment later = it had something to say (replace this file? bad name?): show it again so the app's answer is visible
        if (follow) After(several ? 1500 : 1000, () =>
        {
            if (IsWindow(dlg)) { Reveal(dlg); SetForegroundWindow(dlg); }
            else BringBack(owner);   // the app gets the focus back
        });
    }

    /// Word's dialog is slow to build: the moment it first gets focus its folder view and file-name box may not exist yet, so look again a few times while it is in front.
    private static void Retry(IntPtr fg, int n)
    {
        if (n > 6 || fg == IntPtr.Zero || ClassOf(fg) != "#32770") return;
        GetWindowThreadProcessId(fg, out uint pid); if (pid == Environment.ProcessId) return;
        After(350, () => { if (!IsWindow(fg) || fg == _dialog || GetForegroundWindow() != fg) return; if (IsFileDialog(fg) && (!TakeOver || IsWindowVisible(fg))) Check(fg); else Retry(fg, n + 1); });
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    // ---------- no flash of Windows' own dialog ----------
    // The foreground event comes after the dialog has already been drawn, so the original used to flash up before the picker. Instead, the moment a big dialog window is SHOWN
    // it is made fully see-through (a layered window with alpha 0: still there, just invisible), then recognised within a few tens of milliseconds and hidden for good. Anything that
    // turns out not to be an Open / Save dialog (or a folder picker) gets its colours back at once. A dialog that was taken over stays see-through until it is revealed again.

    private static readonly HashSet<IntPtr> Faded = new();
    private static WinEventDelegate? _early; private static IntPtr _earlyHook;

    private static void StartEarly()
    {
        if (_earlyHook != IntPtr.Zero) return;
        _early = (_, ev, hwnd, obj, child, _, _) => { if (_takeOver && obj == 0 && child == 0) { if (ev == 0x8000) { if (ClassOf(hwnd) == "#32770") Created(hwnd); } else if (ev == 0x8002) Early(hwnd); else if (ev == 0x8001) Forget(hwnd); } };
        _earlyHook = SetWinEventHook(0x8000 /*EVENT_OBJECT_CREATE*/, 0x8002 /*..EVENT_OBJECT_SHOW*/, IntPtr.Zero, _early, 0, 0, 0);
    }

    /// A window is destroyed: its handle may be given to a new window, which must not be taken for the old one ("already taken over", "already see-through").
    private static void Forget(IntPtr h)
    {
        if (Taken.Count + Faded.Count + LeftAlone.Count + Owned.Count + LastIn.Count + EarlyName.Count == 0) return;
        EarlyName.Remove(h); Taken.Remove(h); Faded.Remove(h); LeftAlone.Remove(h); LastIn.Remove(h);
        if (Owned.Remove(h, out var m)) m.Dispose();
    }

    private static void StopEarly() { if (_earlyHook != IntPtr.Zero) { UnhookWinEvent(_earlyHook); _earlyHook = IntPtr.Zero; } }

    /// A dialog is made see-through the moment it is CREATED: Windows shows it about a second later (Notepad: 1.0-1.1 s), and by then it is already invisible. Waiting for the
    /// show event was too late: the app's show came back to us 0.4 s later, and the dialog was on screen for that long. Anything that turns out not to be an Open / Save dialog
    /// (a message box, a settings window, a window that never shows) gets its colours back at once in Poll.
    private static void Created(IntPtr h)
    {
        if (_answering != IntPtr.Zero && GetWindow(h, 4) == _answering) { Faded.RemoveWhere(x => !IsWindow(x)); if (!Faded.Contains(h)) { MakeSeeThrough(h); Faded.Add(h); } return; }
        if (_picker != null || Taken.Contains(h) || Faded.Contains(h) || !CouldBeFileDialog(GetWindowLong(h, -16))) return;
        GetWindowThreadProcessId(h, out uint pid); if (pid == Environment.ProcessId) return;
        if ((GetWindowLong(h, -20) & 0x80000) != 0) return;   // already layered by its own app: not ours to touch
        MakeSeeThrough(h); Faded.Add(h); Poll(h, 0);
    }

    private static void Early(IntPtr h)
    {
        if (_picker != null || Taken.Contains(h) || Faded.Contains(h) || ClassOf(h) != "#32770") return;
        GetWindowThreadProcessId(h, out uint pid); if (pid == Environment.ProcessId) return;
        GetWindowRect(h, out var r); if (r.Right - r.Left < 400 || r.Bottom - r.Top < 250 || !CouldBeFileDialog(GetWindowLong(h, -16))) return;   // message boxes and the like: leave them alone
        if ((GetWindowLong(h, -20) & 0x80000) != 0) return;   // already layered by its own app: not ours to touch
        MakeSeeThrough(h); Faded.Add(h);   // on the helper thread: changing its style waits for its app, which may be busy building the dialog
        Poll(h, 0);
    }

    private static void Poll(IntPtr h, int n)
    {
        After(40, () =>
        {
          try
          {
            if (!IsWindow(h)) { Faded.Remove(h); return; }
            if (Taken.Contains(h)) return;   // the foreground event got there first: it is hidden, and stays see-through until revealed
            if (!IsWindowVisible(h) && !EarlyName.ContainsKey(h) && IsFileDialog(h))   // still being built: its file name is asked for now, so the picker can open with it
            {
                EarlyName[h] = "";
                Off(() => { IntPtr box = FindNameBox(h); return box == IntPtr.Zero ? "" : TextOf(box); }, name => { if (EarlyName.ContainsKey(h)) EarlyName[h] = name ?? ""; });
            }
            // Shown = finished: its file-type list and the app's own controls are built after the name box, and were missed when taken over before that.
            if (IsWindowVisible(h) && IsFileDialog(h)) { _dialog = h; if (TryTakeOver(h)) { Hide(); return; } Miss(h, "not taken over (folder picker, picker already open, or another DeskDrawer has it)"); Unfade(h); return; }   // not taken over (a folder picker, or another DeskDrawer has it): back to normal
            if (IsWindowVisible(h) && (GetWindowLong(h, -16) & 0x40000 /*WS_THICKFRAME*/) == 0 && FindNameBox(h) == IntPtr.Zero) { Unfade(h); return; }   // a fixed-size window without a name box: some other dialog
            if (n >= 2 && IsWindowVisible(h) && HasView(h) && FindNameBox(h) == IntPtr.Zero) { Unfade(h); return; }   // shown (so fully built), but no file-name box: some other dialog, give it back at once. Not before it shows: a Save dialog adds its name box last
            if (n >= 3 && IsWindowVisible(h) && !LooksLikeFileDialog(h)) { Unfade(h); return; }   // shown without any of a file dialog's parts (a settings window, a wizard): back at once. Not before: a Save dialog adds those parts late
            if (IsWindowVisible(h)) { GetWindowRect(h, out var rr); if (rr.Right - rr.Left < 400 || rr.Bottom - rr.Top < 250) { Unfade(h); return; } }   // a message box and the like: small, leave it alone
            if (n == 62 && IsWindowVisible(h)) Unfade(h);   // a window you can SEE never stays see-through for long; one that is not shown yet is harmless, and a slow app (Claude under load: 5-10 s) must not get its dialog back half built
            if (n >= 125 && (n >= 375 || IsWindowVisible(h))) { if (Faded.Contains(h)) Unfade(h); Miss(h, "not a file dialog (or never finished building) after " + (n * 40 / 1000) + " s"); } else Poll(h, n + 1);
          }
          catch { Unfade(h); }   // whatever goes wrong, the dialog must never stay invisible
        });
    }

    /// A file dialog that is still being built already has one of these; any other dialog never does.
    private static bool LooksLikeFileDialog(IntPtr h) { int kids = 0; bool part = false; EnumChildWindows(h, (c, _) => { kids++; if (ClassOf(c) is "DUIViewWndClassName" or "SHELLDLL_DefView" or "ComboBoxEx32" or "CtrlNotifySink" or "DirectUIHWND") part = true; return !part; }, IntPtr.Zero); return part || kids == 0; }
    private static void FadeOut(IntPtr h)
    {
        if (Faded.Contains(h) || (GetWindowLong(h, -20) & 0x80000) != 0) return;
        MakeSeeThrough(h); Faded.Add(h);
    }
    private static bool HasView(IntPtr h) { bool v = false; EnumChildWindows(h, (c, _) => { if (ClassOf(c) is "DUIViewWndClassName" or "SHELLDLL_DefView") v = true; return !v; }, IntPtr.Zero); return v; }
    /// Good news (taken over, where it started) is only written when a file called takeover.verbose sits next to takeover.log: the log is for misses.
    private static void Note(IntPtr h, string what) { if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "takeover.verbose"))) Miss(h, what); }

    /// takeover.log (next to settings.json): every dialog that looked like one but was left alone, with what it contained, so a miss can be understood instead of guessed.
    private static readonly object MissLock = new();
    private static void Miss(IntPtr h, string why) => System.Threading.Tasks.Task.Run(() => MissNow(h, why));   // reads another app's window (up to a second if it hangs): never on the picker's thread
    private static void MissNow(IntPtr h, string why)
    {
        try
        {
            GetWindowThreadProcessId(h, out uint pid); string proc = "?"; try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            var kids = new List<string>(); EnumChildWindows(h, (c, _) => { var k = ClassOf(c) + "#" + GetDlgCtrlID(c); if (!kids.Contains(k) && kids.Count < 40) kids.Add(k); return true; }, IntPtr.Zero);
            GetWindowRect(h, out var r);
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskDrawer", "takeover.log");
            lock (MissLock)
            {
            if (File.Exists(path) && new FileInfo(path).Length > 200_000) { var keep = File.ReadAllLines(path); File.WriteAllLines(path, keep.Skip(keep.Length / 2)); }   // the newer half stays
            File.AppendAllText(path, $"{DateTime.Now:MM-dd HH:mm:ss} {proc} {r.Right - r.Left}x{r.Bottom - r.Top} \"{TextOf(h)}\": {why}; nameBox={(FindNameBox(h) != IntPtr.Zero)}; children: {string.Join(" ", kids)}{Environment.NewLine}");
            }
        }
        catch { }
    }

    private static void Unfade(IntPtr h)
    {
        if (!Faded.Remove(h) || !IsWindow(h)) return;
        MakeOpaque(h);
    }

    /// The original dialog back on screen (something to answer, or the picker failed).
    private static void Reveal(IntPtr h) { Miss(h, "dialog shown again by " + new System.Diagnostics.StackFrame(1).GetMethod()?.Name); Unfade(h); ShowWindow(h, 5); UnfadeOwned(h); }

    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);

    internal static bool PickerOpen => _picker != null;
    internal static void TestAnswer(string path) => _picker?.TestAnswer(path);
    internal static void TestCancel() => _picker?.Close();
    internal static void TestType(string name) => _picker?.TestType(name);

    /// The app that asked for the dialog comes to the front again, restored if it ended up minimised.
    private static void BringBack(IntPtr owner)
    {
        if (owner == IntPtr.Zero || !IsWindow(owner)) return;
        if (IsIconic(owner)) ShowWindow(owner, 9 /*SW_RESTORE*/);
        SetForegroundWindow(owner);
    }

    private static void PressCancel(IntPtr dlg)
    {
        IntPtr cancel = IntPtr.Zero;
        EnumChildWindows(dlg, (c, _) => { if (ClassOf(c) == "Button" && GetDlgCtrlID(c) == 2) { cancel = c; return false; } return true; }, IntPtr.Zero);
        if (cancel != IntPtr.Zero) PostMessage(cancel, 0x00F5, IntPtr.Zero, IntPtr.Zero); else PostMessage(dlg, 0x0111, (IntPtr)2, IntPtr.Zero);
    }

    /// Runs then() once the dialog has gone to the folder that was typed into it: its address bar shows that folder, or has changed from what it showed before (it shows
    /// "Documents", not the path, for the well-known folders). Looks every 60 ms. After 1.5 s it runs anyway: a dialog whose address bar can't be read still gets its answer.
    /// "Microsoft Word", "Quartus Prime"...: the app's own description, else its exe name. Empty when it can't be read (an elevated app).
    private static string AppNameOf(IntPtr dlg)
    {
        try { GetWindowThreadProcessId(dlg, out uint pid); using var pr = System.Diagnostics.Process.GetProcessById((int)pid); var d = pr.MainModule?.FileVersionInfo.FileDescription; return string.IsNullOrWhiteSpace(d) ? pr.ProcessName : d.Trim(); }
        catch { return ""; }
    }

    internal static bool SameFolder(string shown, string wanted) => shown.Length > 0 && string.Equals(shown.TrimEnd('\\'), wanted.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    internal static bool Arrived(string shownNow, string shownBefore, string wanted) => SameFolder(shownNow, wanted) || (shownNow.Length > 0 && !string.Equals(shownNow, shownBefore, StringComparison.OrdinalIgnoreCase));
    private static void WhenIn(IntPtr dlg, string folder, string before, int n, Action then) => After(n == 0 ? 120 : 60, () => { if (!IsWindow(dlg)) return; if (n >= 23 || Arrived(Describe(dlg).Folder, before, folder)) then(); else WhenIn(dlg, folder, before, n + 1, then); });

    private static void After(int ms, Action a) { var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) }; t.Tick += (_, _) => { t.Stop(); a(); }; t.Start(); }

    /// WM_GETTEXT, not GetWindowText: that one returns nothing for an edit or combo box that belongs to another process.
    private static string TextOf(IntPtr h) { var sb = new StringBuilder(1024); SendMessage(h, 0x000D, (IntPtr)sb.Capacity, sb); return sb.ToString(); }

    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
}
