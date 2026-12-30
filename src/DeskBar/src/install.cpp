#include "pch.h"
#include "app.h"

// Install / uninstall. DeskBar.exe is one self-contained file (static CRT, no framework), so the "installer" is the same exe: run it as
// "DeskBar.exe --install" (or rename it to anything containing "Setup" and double-click). Nothing needs admin rights.
namespace {
#ifdef PINK
const wchar_t* kDirName = L"DeskBar"; const wchar_t* kEdition = L" (pink edition)";
#else
const wchar_t* kDirName = L"DeskBar3"; const wchar_t* kEdition = L"";
#endif
// ...\Programs\DeskBar3\bin: the exact path Programs\DeskBar3\DeskBar.exe was refused ("Access is denied") on the first machine for a reason we never found, other paths run fine
ws InstallDir() { return KnownFolder(FOLDERID_LocalAppData) + L"\\Programs\\" + kDirName + L"\\bin"; }
ws StartMenuDir() { return KnownFolder(FOLDERID_StartMenu) + L"\\Programs\\DeskBar"; }
ws g_runOut;   // what the last waited-for command printed (says why it failed)
ws Ps(const ws& script) { return L"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script + L"\""; }   // script must not contain double quotes
DWORD Run(const ws& cmd, bool wait = true) {
    ws c = cmd; STARTUPINFOW si{sizeof si}; si.dwFlags = STARTF_USESHOWWINDOW; si.wShowWindow = SW_HIDE; PROCESS_INFORMATION pi{}; DWORD code = (DWORD)-1; g_runOut.clear();
    HANDLE rd = nullptr, wr = nullptr; SECURITY_ATTRIBUTES sa{sizeof sa, nullptr, TRUE};
    if (wait && CreatePipe(&rd, &wr, &sa, 0)) { SetHandleInformation(rd, HANDLE_FLAG_INHERIT, 0); si.dwFlags |= STARTF_USESTDHANDLES; si.hStdOutput = wr; si.hStdError = wr; si.hStdInput = GetStdHandle(STD_INPUT_HANDLE); }
    // started without a console, in its own process group and outside any job: closing the terminal that ran the installer must not kill DeskBar
    DWORD fl = wait ? CREATE_NO_WINDOW : DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_BREAKAWAY_FROM_JOB;
    BOOL ok = CreateProcessW(nullptr, c.data(), nullptr, nullptr, wr != nullptr, fl, nullptr, nullptr, &si, &pi);
    if (!ok && !wait) ok = CreateProcessW(nullptr, c.data(), nullptr, nullptr, FALSE, DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP, nullptr, nullptr, &si, &pi);
    if (wr) CloseHandle(wr);
    if (ok) {
        if (wait) { std::string out; char b[512]; DWORD n; while (rd && ReadFile(rd, b, sizeof b, &n, nullptr) && n) out.append(b, n); WaitForSingleObject(pi.hProcess, 20000); GetExitCodeProcess(pi.hProcess, &code); g_runOut = Widen(out); }
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
    } else g_runOut = Fmt(L"could not start (%lu)", GetLastError());
    if (ok && !wait) code = 0;
    if (rd) CloseHandle(rd); return code;
}
void IL(const wchar_t* f, ...) {   // install.log next to the installer exe (the user's real folder, readable from anywhere)
    static ws path; if (path.empty()) { wchar_t m[MAX_PATH]; GetModuleFileNameW(nullptr, m, MAX_PATH); path = DirOf(m) + L"\\install.log"; }
    va_list va; va_start(va, f); wchar_t b[1500]; _vsnwprintf_s(b, _TRUNCATE, f, va); va_end(va);
    SYSTEMTIME t; GetLocalTime(&t); std::string line = Narrow(Fmt(L"%02d:%02d:%02d %s\r\n", t.wHour, t.wMinute, t.wSecond, b));
    HANDLE h = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) { DWORD w; WriteFile(h, line.data(), (DWORD)line.size(), &w, nullptr); CloseHandle(h); }
}
int CountAt(const ws& dir) {
    int n = 0; HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return -1; PROCESSENTRY32W pe{sizeof pe};
    for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) if (EqI(pe.szExeFile, L"DeskBar.exe") && StartsI(ExePathOfPid(pe.th32ProcessID), dir + L"\\")) n++;
    CloseHandle(s); return n;
}
void MakeShortcut(const ws& lnk, const ws& target, const ws& args, const ws& desc) {
    ComPtr<IShellLinkW> sl; if (FAILED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&sl)))) return;
    sl->SetPath(target.c_str()); sl->SetArguments(args.c_str()); sl->SetDescription(desc.c_str()); sl->SetIconLocation(target.c_str(), 0); sl->SetWorkingDirectory(DirOf(target).c_str());
    ComPtr<IPersistFile> pf; if (SUCCEEDED(sl.As(&pf))) pf->Save(lnk.c_str(), TRUE);
}
// Ended with kExitQuit: a supervisor that sees its bar go this way leaves it closed instead of starting it again (update, uninstall).
void KillOthersAt(const ws& dir) {   // by install path, never by image name: that would also kill other copies (DeskBar2, a dev build)
    HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return; PROCESSENTRY32W pe{sizeof pe};
    for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) {
        if (pe.th32ProcessID == GetCurrentProcessId()) continue; ws p = ExePathOfPid(pe.th32ProcessID); if (p.empty() || !StartsI(p, dir + L"\\")) continue;
        HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, pe.th32ProcessID); if (h) { TerminateProcess(h, kExitQuit); CloseHandle(h); }
    }
    CloseHandle(s);
}
// Only one DeskBar may run (DB3.Instance), so an older copy started from anywhere else (an old install folder, a stale Run key, a copy run from Downloads)
// keeps the bar and the freshly installed one quits at once: the tester saw "an older version" after installing. Stop every DeskBar.exe but this process.
// Dev copies are named DeskBar_*_BUILD.exe and are left alone.
int KillStrayCopies() {
    int n = 0; HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return 0; PROCESSENTRY32W pe{sizeof pe};
    for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) {
        if (pe.th32ProcessID == GetCurrentProcessId() || !EqI(pe.szExeFile, L"DeskBar.exe")) continue;
        IL(L"stopping running DeskBar: pid %lu %s", pe.th32ProcessID, ExePathOfPid(pe.th32ProcessID).c_str());
        HANDLE h = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pe.th32ProcessID); if (h) { if (TerminateProcess(h, kExitQuit)) n++; else IL(L"  could not stop it (%lu)", GetLastError()); WaitForSingleObject(h, 2000); CloseHandle(h); }
    }
    CloseHandle(s); return n;
}
}

// At sign-in an older DeskBar can start first (the pink edition's own task "DeskBar3Pink", a copy in another folder, a leftover start-up entry) and,
// since only one DeskBar may run, the installed one then quit: after every restart the PC was back on the old version. The installed copy now wins:
// it stops every DeskBar.exe that runs from another folder and switches the old editions' sign-in tasks off (disabled, not deleted). True = it stopped one.
bool EvictOlderCopies() {
    wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH); ws dir = InstallDir();
    if (!EqI(self, dir + L"\\DeskBar.exe") || GetEnvironmentVariableW(L"DB3_DATA", nullptr, 0)) return false;   // only the installed copy does this, never a dev or test run
    LogInit(false); int n = 0; HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return false; PROCESSENTRY32W pe{sizeof pe};
    for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) {
        if (pe.th32ProcessID == GetCurrentProcessId() || !EqI(pe.szExeFile, L"DeskBar.exe")) continue;
        ws p = ExePathOfPid(pe.th32ProcessID); if (p.empty() || StartsI(p, dir + L"\\")) continue;
        HANDLE h = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pe.th32ProcessID); bool done = false;
        if (h) { done = TerminateProcess(h, kExitQuit) != 0; WaitForSingleObject(h, 2000); CloseHandle(h); }
        Log(L"an older DeskBar was running from %s: %s", p.c_str(), done ? L"stopped, this version takes over" : L"could not stop it"); if (done) n++;
    }
    CloseHandle(s);
    if (n) {
#ifndef PINK
        Run(L"schtasks.exe /Change /TN DeskBar3Pink /DISABLE");
#endif
        Run(L"schtasks.exe /Change /TN DeskBar2 /DISABLE");
    }
    return n > 0;
}

// The sign-in task: at sign-in, normal rights, above-normal priority (the default "below normal" made sign-in much slower), restart 3x/1 min, no time limit.
DWORD RegisterSignInTask(const ws& exe) {
    ws user = []() { wchar_t u[256], d[256]; DWORD un = 256, dn = 256; GetUserNameW(u, &un); GetEnvironmentVariableW(L"USERDOMAIN", d, dn); return ws(d) + L"\\" + u; }();
    ws xml = L"<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + L"</UserId></LogonTrigger></Triggers>"
        L"<Principals><Principal id=\"A\"><UserId>" + user + L"</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>"
        L"<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>3</Priority>"
        L"<RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure></Settings>"
        L"<Actions Context=\"A\"><Exec><Command>" + exe + L"</Command><Arguments>--supervise</Arguments></Exec></Actions></Task>";
    ws xf = DirOf(exe) + L"\\task.xml"; { std::string raw((const char*)xml.c_str(), xml.size() * 2); raw.insert(0, "\xFF\xFE", 2); WriteAtomic(xf, raw); }
    ws xq = xf; for (size_t p = 0; (p = xq.find(L'\'', p)) != ws::npos; p += 2) xq.insert(p, L"'");   // PowerShell single-quote escaping (a user name can hold an apostrophe)
    DWORD rc = Run(Ps(L"Register-ScheduledTask -TaskName '" N_TASK L"' -Xml (Get-Content -Raw -LiteralPath '" + xq + L"') -Force | Out-Null")); DeleteFileW(xf.c_str());   // schtasks.exe fails on some PCs; the ScheduledTasks cmdlets don't
    return rc;
}

// What the task is doing: "Ready", "Running", "Disabled"; empty when there is no such task; "?" when PowerShell could not tell (never treated as missing).
ws SignInTaskState() {
    DWORD rc = Run(Ps(L"$t = Get-ScheduledTask -TaskName '" N_TASK L"' -ErrorAction SilentlyContinue; if ($t) { [string]$t.State } else { '' }"));
    if (rc != 0) return L"?";
    ws s = g_runOut; while (!s.empty() && (s.back() == L'\r' || s.back() == L'\n' || s.back() == L' ')) s.pop_back(); return s;
}

// Windows' own edge swipes: with the taskbar hidden, a finger swiped up from the bottom edge opens Windows' Start before any app sees it (recorded
// 2026-11-27: no press ever reached DeskBar). The only switch is the machine policy HKLM\...\EdgeUI AllowEdgeSwipe=0 (HKCU\Software\Policies is
// SYSTEM-owned, read-only for the user), so DeskBar asks for admin ONCE to set it and puts the old state back on uninstall.
// What was there before is kept next to it as DeskBarPrevAllowEdgeSwipe (0xFFFFFFFF = there was no value).
namespace {
const wchar_t* kEdgeKey = L"SOFTWARE\\Policies\\Microsoft\\Windows\\EdgeUI";
const wchar_t* kEdgeMarker = L"DeskBarPrevAllowEdgeSwipe";
const DWORD kEdgeAbsent = 0xFFFFFFFF;
struct EdgeState { bool hasVal = false; DWORD val = 0; bool hasMarker = false; DWORD marker = 0; };
// The pure decision: what the key should hold after "--edgeswipe off|on" (self-tested)
EdgeState EdgeNext(EdgeState s, bool off) {
    if (off) {
        if (!s.hasMarker && !(s.hasVal && s.val == 0)) { s.hasMarker = true; s.marker = s.hasVal ? s.val : kEdgeAbsent; }   // already 0 without a marker: someone else's choice, nothing to undo later
        s.hasVal = true; s.val = 0;
    } else if (s.hasMarker) {
        s.hasVal = s.marker != kEdgeAbsent; s.val = s.hasVal ? s.marker : 0; s.hasMarker = false;
    }
    return s;
}
bool RegDword(HKEY k, const wchar_t* name, DWORD& v) { DWORD t = 0, n = sizeof v; return RegQueryValueExW(k, name, nullptr, &t, (BYTE*)&v, &n) == 0 && t == REG_DWORD; }
EdgeState EdgeRead() {
    EdgeState s; HKEY k; if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, kEdgeKey, 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &k) != 0) return s;
    s.hasVal = RegDword(k, L"AllowEdgeSwipe", s.val); s.hasMarker = RegDword(k, kEdgeMarker, s.marker); RegCloseKey(k); return s;
}
const wchar_t* kAskKey = L"Software\\DeskBar3"; const wchar_t* kAskVal = L"EdgeSwipeAsked";
bool EdgeAsked() { DWORD v = 0, n = sizeof v; return RegGetValueW(HKEY_CURRENT_USER, kAskKey, kAskVal, RRF_RT_REG_DWORD, nullptr, &v, &n) == 0 && v; }
bool EdgeNeedsAsk() { EdgeState s = EdgeRead(); return !EdgeAsked() && !(s.hasVal && s.val == 0); }
// Runs this exe elevated with "--edgeswipe off|on"; a cancelled UAC prompt or a failure is logged and never stops install / uninstall / the bar
void EdgeSwipeAsk(bool off) {
    wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH);
    SHELLEXECUTEINFOW e{sizeof e}; e.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC; e.lpVerb = L"runas"; e.lpFile = self; e.lpParameters = off ? L"--edgeswipe off" : L"--edgeswipe on"; e.nShow = SW_HIDE;
    DWORD code = (DWORD)-1;
    if (ShellExecuteExW(&e)) { if (e.hProcess) { WaitForSingleObject(e.hProcess, 20000); GetExitCodeProcess(e.hProcess, &code); CloseHandle(e.hProcess); } }
    else code = GetLastError();   // ERROR_CANCELLED (1223) = the user said no
    Log(L"edge swipes %s: asked for admin, result %lu%s", off ? L"off" : L"on", code, code == ERROR_CANCELLED ? L" (cancelled by the user)" : L"");
    IL(L"edge swipes %s: result %lu", off ? L"off" : L"on", code);
    if (off) { DWORD one = 1; RegSetKeyValueW(HKEY_CURRENT_USER, kAskKey, kAskVal, REG_DWORD, &one, sizeof one); }   // asked once: never again, whatever the answer
}
}

// "--edgeswipe off|on", run elevated by EdgeSwipeAsk: touches only AllowEdgeSwipe and its marker. 0 = done.
int EdgeSwipeSet(bool off) {
    HKEY k; LSTATUS rc = RegCreateKeyExW(HKEY_LOCAL_MACHINE, kEdgeKey, 0, nullptr, 0, KEY_QUERY_VALUE | KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &k, nullptr);
    if (rc != 0) { Log(L"edge swipes %s: cannot open the policy key (%ld)", off ? L"off" : L"on", rc); return 1; }
    EdgeState a = EdgeRead(), b = EdgeNext(a, off); LSTATUS w = 0;
    if (b.hasVal && (!a.hasVal || a.val != b.val)) w |= RegSetValueExW(k, L"AllowEdgeSwipe", 0, REG_DWORD, (const BYTE*)&b.val, sizeof b.val);
    if (!b.hasVal && a.hasVal) w |= RegDeleteValueW(k, L"AllowEdgeSwipe");
    if (b.hasMarker && !a.hasMarker) w |= RegSetValueExW(k, kEdgeMarker, 0, REG_DWORD, (const BYTE*)&b.marker, sizeof b.marker);
    if (!b.hasMarker && a.hasMarker) w |= RegDeleteValueW(k, kEdgeMarker);
    DWORD subs = 1, vals = 1; RegQueryInfoKeyW(k, nullptr, nullptr, nullptr, &subs, nullptr, nullptr, &vals, nullptr, nullptr, nullptr, nullptr); RegCloseKey(k);
    if (!subs && !vals) RegDeleteKeyExW(HKEY_LOCAL_MACHINE, kEdgeKey, KEY_WOW64_64KEY, 0);   // ours alone and now empty
    Log(L"edge swipes %s: AllowEdgeSwipe %s -> %s, marker %s -> %s, write %ld", off ? L"off" : L"on",
        a.hasVal ? Fmt(L"%lu", a.val).c_str() : L"absent", b.hasVal ? Fmt(L"%lu", b.val).c_str() : L"absent",
        a.hasMarker ? Fmt(L"%lX", a.marker).c_str() : L"none", b.hasMarker ? Fmt(L"%lX", b.marker).c_str() : L"none", w);
    return w == 0 ? 0 : 1;
}

// Existing users who update: once, from the installed copy a minute after start (never a dev or test copy)
void EdgeSwipeOnUpdate() {
    wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH);
    if (!EqI(self, InstallDir() + L"\\DeskBar.exe") || GetEnvironmentVariableW(L"DB3_DATA", nullptr, 0) || !EdgeNeedsAsk()) return;
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED); EdgeSwipeAsk(true); CoUninitialize();
}

bool EdgeSwipeSelfTest(ws& detail) {
    auto st = [](bool hv, DWORD v, bool hm, DWORD m) { EdgeState s; s.hasVal = hv; s.val = v; s.hasMarker = hm; s.marker = m; return s; };
    auto same = [](EdgeState a, EdgeState b) { return a.hasVal == b.hasVal && (!a.hasVal || a.val == b.val) && a.hasMarker == b.hasMarker && (!a.hasMarker || a.marker == b.marker); };
    EdgeState absent = st(false, 0, false, 0), one = st(true, 1, false, 0), zero = st(true, 0, false, 0);
    bool ok = true; auto t = [&](const wchar_t* n, bool c) { if (!c) { ok = false; detail += n; detail += L" "; } };
    t(L"absent-off", same(EdgeNext(absent, true), st(true, 0, true, kEdgeAbsent)));
    t(L"absent-roundtrip", same(EdgeNext(EdgeNext(absent, true), false), absent));
    t(L"one-roundtrip", same(EdgeNext(EdgeNext(one, true), false), one));
    t(L"zero-kept", same(EdgeNext(EdgeNext(zero, true), false), zero));   // set by someone else: uninstall leaves it
    t(L"off-twice", same(EdgeNext(EdgeNext(one, true), true), EdgeNext(one, true)));   // a second "off" keeps the first marker
    t(L"on-without-marker", same(EdgeNext(one, false), one));
    return ok;
}

// New program file into place. It is staged beside the old one first, so a copy that fails neither stops the running DeskBar nor damages it;
// stop() is called only once the new file is there, and again before each retry (a copy restarted in the meantime holds the file).
bool ReplaceProgram(const ws& from, const ws& to, const std::function<void()>& stop, int tries = 6) {
    ws staged = to + L".new";
    if (!CopyFileW(from.c_str(), staged.c_str(), FALSE)) { IL(L"copy failed %lu", GetLastError()); return false; }
    for (int i = 0; i < tries; i++) {
        stop(); if (MoveFileExW(staged.c_str(), to.c_str(), MOVEFILE_REPLACE_EXISTING)) return true;
        IL(L"replace try %d failed %lu", i + 1, GetLastError()); Sleep(700);
    }
    DeleteFileW(staged.c_str()); return false;
}
// Switched off in Settings > "Start DeskBar when I sign in" (a missing task, or no answer, is not "off").
bool SignInSwitchedOff() {
    return Run(Ps(L"$t = Get-ScheduledTask -TaskName '" N_TASK L"' -ErrorAction SilentlyContinue; if ($t -and -not $t.Settings.Enabled) { 'off' }")) == 0 && g_runOut.find(L"off") != ws::npos;
}
// Through the sign-in task; directly when that is switched off or will not run.
void StartBar(const ws& exe, bool viaTask) {
    if (viaTask) { DWORD r2 = Run(Ps(L"Start-ScheduledTask -TaskName '" N_TASK L"'")); IL(L"task run rc=%lu out=%s", r2, g_runOut.c_str()); if (r2 == 0) return; }
    DWORD r3 = Run(L"\"" + exe + L"\" --supervise", false); IL(L"direct start rc=%lu err=%s", r3, g_runOut.c_str());
}

bool ReplaceProgramSelfTest(ws& detail) {
    ws from = DataPath(L"new.bin"), to = DataPath(L"old.bin"); DeleteFileW(from.c_str()); int stops = 0; auto stop = [&] { stops++; };
    auto text = [&] { std::string s; ReadAll(to, s); return s; };
    WriteAtomic(to, std::string("old"));
    bool missing = !ReplaceProgram(from, to, stop, 1) && stops == 0 && text() == "old";   // nothing to copy: the running one is never stopped
    WriteAtomic(from, std::string("new"));
    HANDLE hold = CreateFileW(to.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    bool held = !ReplaceProgram(from, to, stop, 2) && stops == 2 && text() == "old" && !FileExists(to + L".new");   // can't be replaced: the old one stays whole
    CloseHandle(hold);
    bool done = ReplaceProgram(from, to, stop, 1) && text() == "new";
    DeleteFileW(from.c_str()); DeleteFileW(to.c_str()); detail = Fmt(L"missing %d, held %d, replaced %d", missing, held, done); return missing && held && done;
}

int RunInstall() {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED); LogInit(false);
    bool yes = wcsstr(GetCommandLineW(), L"--yes") != nullptr;   // already confirmed by the user: no dialogs
    bool askEdge = !yes && EdgeNeedsAsk();   // a silent (--yes) install never pops UAC: the installed bar asks once a minute after it starts
    if (!yes && MessageBoxW(nullptr, Fmt(L"Install DeskBar%s?\n\nIt replaces the Windows taskbar, Start menu and Quick Settings for your account.\nDeskBar2, if installed, is switched off (its sign-in task is disabled, not deleted).\nYou can remove DeskBar any time from Start > DeskBar > Uninstall DeskBar.%s", kEdition,
        askEdge ? L"\n\nWindows will ask once for permission to turn off its edge swipes, so swiping up opens DeskBar's Start." : L"").c_str(), L"DeskBar", MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND) != IDYES) return 0;
    wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH); ws dir = InstallDir(), exe = dir + L"\\DeskBar.exe";
#ifndef PINK
    {   // the previous generation (DeskBar2) would fight us for the taskbar: switch its sign-in task off and stop it. Undo: schtasks /Change /TN DeskBar2 /ENABLE
        Run(L"schtasks.exe /Change /TN DeskBar2 /DISABLE"); KillOthersAt(KnownFolder(FOLDERID_LocalAppData) + L"\\Programs\\DeskBar2");
    }
#endif
    IL(L"install start: self=%s target=%s elevated-user=%s", self, exe.c_str(), KnownFolder(FOLDERID_LocalAppData).c_str());
    bool off = SignInSwitchedOff();   // asked before the task is registered again, which would switch it back on (every update did)
    SHCreateDirectoryExW(nullptr, dir.c_str(), nullptr);
    bool stopped = false; auto stop = [&] { KillStrayCopies(); stopped = true; Sleep(500); };
    if (EqI(self, exe)) stop();
    else if (!ReplaceProgram(self, exe, stop)) {   // the old DeskBar keeps running or is started again, and the user is told (also after an update, which runs with --yes)
        bool old = FileExists(exe); if (stopped) { Explorer::Restore(); if (old) StartBar(exe, !off); }
        MessageBoxW(nullptr, old ? L"DeskBar couldn't put the new version in place, so you still have the previous one." : L"Couldn't copy DeskBar into place.", L"DeskBar", MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND); return 1;
    }
    if (ContainsI(FileNameOf(self), L"bugs")) {   // the tester's setup works with ANY build: it switches reports on, then installs the newest DeskBar from GitHub if that is newer than itself
        LoadSettings(); S.bugReports = true; SaveSettingsNow();
        ws newest; if (UpdateFetchLatest(newest)) {
            DWORD rc = Run(L"\"" + newest + L"\" --yes"); IL(L"bugs setup: installed the newest release instead of this older build, rc=%lu", rc);
            if (rc == 0) { if (!yes) MessageBoxW(nullptr, L"The newest DeskBar is installed and starting, with \"Report a bug\" switched on.", L"DeskBar", MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND); return 0; }
        }   // offline, or this already is the newest: install this one
    }
    if (ContainsI(FileNameOf(self), L"bugs")) {   // DeskBar-Setup-Bugs.exe: the tester's copy, with "Report a bug to Claude" switched on (kept across updates: it is a setting)
        LoadSettings(); S.bugReports = true; SaveSettingsNow(); IL(L"bug reports switched on");
    }
    DWORD rc = RegisterSignInTask(exe);
    if (rc != 0) { Log(L"install: Register-ScheduledTask failed (%lu): %s", rc, g_runOut.c_str()); IL(L"Register-ScheduledTask failed (%lu): %s", rc, g_runOut.c_str()); if (!yes) MessageBoxW(nullptr, (L"Couldn't create the sign-in task (DeskBar will still start through the Run key):\n\n" + g_runOut).c_str(), L"DeskBar", MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND); }
    if (rc == 0 && off) SetSignInTask(false);
    if (rc != 0 && !off) {   // no scheduled-task rights: fall back to the HKCU Run key (sign-in start is delayed by Windows, but it works)
        HKEY k; if (RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0, nullptr, 0, KEY_WRITE, nullptr, &k, nullptr) == 0) { ws v = L"\"" + exe + L"\" --supervise"; RegSetValueExW(k, L"DeskBar", 0, REG_SZ, (const BYTE*)v.c_str(), (DWORD)(v.size() + 1) * 2); RegCloseKey(k); }
    }
    if (rc == 0) {   // the task starts DeskBar: a Run value left by an older install (maybe pointing at an old copy) would only race it
        HKEY k; if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0, KEY_SET_VALUE, &k) == 0) { if (RegDeleteValueW(k, L"DeskBar") == 0) IL(L"removed old Run value"); RegCloseKey(k); }
    }
    SHCreateDirectoryExW(nullptr, StartMenuDir().c_str(), nullptr);
    MakeShortcut(StartMenuDir() + L"\\DeskBar.lnk", exe, L"--supervise", L"Start DeskBar"); MakeShortcut(StartMenuDir() + L"\\Uninstall DeskBar.lnk", exe, L"--uninstall", L"Remove DeskBar");
    IL(L"task create rc=%lu out=%s", rc, g_runOut.c_str());
    if (askEdge) EdgeSwipeAsk(true);   // files and shortcuts are in place; before the bar starts, so its own once-check finds it asked
    StartBar(exe, rc == 0 && !off);
    Sleep(4000); IL(L"DeskBar processes running from the install dir: %d", CountAt(dir));
    if (!yes) MessageBoxW(nullptr, L"DeskBar is installed and starting.", L"DeskBar", MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND); return 0;
}
int RunUninstall() {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED); LogInit(false); LoadSettings();
    if (MessageBoxW(nullptr, L"Remove DeskBar and bring back the Windows taskbar?", L"DeskBar", MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND) != IDYES) return 0;
    ws dir = InstallDir(); Run(Ps(L"Stop-ScheduledTask -TaskName '" N_TASK L"'")); KillOthersAt(dir); Sleep(700); StayAwakeStop(); LayoutGoBack();
    Explorer::Restore(); Sleep(400);
    Run(Ps(L"Unregister-ScheduledTask -TaskName '" N_TASK L"' -Confirm:$false")); { HKEY k; if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0, KEY_WRITE, &k) == 0) { RegDeleteValueW(k, L"DeskBar"); RegCloseKey(k); } }
    SnapLayoutsRemove();   // Windows' own drag-to-top layouts back, if DeskBar had turned them off
    if (EdgeRead().hasMarker) EdgeSwipeAsk(false);   // only when DeskBar was the one that turned them off
    RegDeleteKeyValueW(HKEY_CURRENT_USER, kAskKey, kAskVal);
    RegDeleteKeyW(HKEY_CURRENT_USER, L"Software\\Classes\\AppUserModelId\\DeskSuite.DeskBar");   // the battery reminders' sender name
    ws sm = StartMenuDir(); DeleteFileW((sm + L"\\DeskBar.lnk").c_str()); DeleteFileW((sm + L"\\Uninstall DeskBar.lnk").c_str()); RemoveDirectoryW(sm.c_str());
    Run(L"cmd.exe /c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + DirOf(dir) + L"\"", false);   // the folder goes once this process has ended
    MessageBoxW(nullptr, L"DeskBar was removed.", L"DeskBar", MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND); return 0;
}

// Self-heal: DeskBar once stopped starting with Windows because its sign-in task was gone (nothing else started it, and nothing said so).
// The installed copy checks once, a minute after it starts, and puts the task back when it is missing. A dev or test copy never touches it.
void EnsureSignInTask() {
    wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH); ws exe = InstallDir() + L"\\DeskBar.exe";
    if (!EqI(self, exe) || GetEnvironmentVariableW(L"DB3_DATA", nullptr, 0)) return;
    if (!SignInTaskState().empty()) return;   // there (whatever its state: a disabled task is the user's choice), or PowerShell could not tell ("?"): leave it alone
    DWORD rc = RegisterSignInTask(exe); Log(L"sign-in task was missing: re-created, rc=%lu %s", rc, g_runOut.c_str());
    if (rc != 0) {   // no scheduled-task rights: fall back to the HKCU Run key (a minute or two later at sign-in, but it works)
        HKEY k; if (RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0, nullptr, 0, KEY_WRITE, nullptr, &k, nullptr) == 0) { ws v = L"\"" + exe + L"\" --supervise"; RegSetValueExW(k, L"DeskBar", 0, REG_SZ, (const BYTE*)v.c_str(), (DWORD)(v.size() + 1) * 2); RegCloseKey(k); }
    }
}

// Settings > "Start DeskBar when I sign in": on re-creates the task if it is gone, then enables it; off disables it.
void SetSignInTask(bool on) {
    if (on && SignInTaskState() == L"") { wchar_t self[MAX_PATH]; GetModuleFileNameW(nullptr, self, MAX_PATH); RegisterSignInTask(self); }
    Run(Ps(std::wstring(on ? L"Enable" : L"Disable") + L"-ScheduledTask -TaskName '" N_TASK L"' | Out-Null"));
}

// dev: --signintest <report>: the self-heal's view of the sign-in task; when it is missing, re-creates it for the INSTALLED exe exactly as the installer does. Touches the real task: run it on purpose.
int SignInTest(const ws& report) {
    ws exe = InstallDir() + L"\\DeskBar.exe", before = SignInTaskState(), out; DWORD rc = 0;
    if (before.empty()) { rc = RegisterSignInTask(exe); out = g_runOut; }
    ws after = SignInTaskState();
    WriteAtomic(report, Narrow(Fmt(L"before=[%s] register rc=%lu after=[%s] %s\r\n", before.c_str(), rc, after.c_str(), out.c_str())));
    return after.empty() || after == L"?" ? 1 : 0;
}
