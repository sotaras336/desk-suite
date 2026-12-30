#include "pch.h"
#include "app.h"
#include "flyout.h"

bool g_dev = true, g_quiet = false; HINSTANCE g_inst;

// ---------- monitors ----------
std::vector<Mon> Monitors() {
    std::vector<Mon> v;
    EnumDisplayMonitors(nullptr, nullptr, [](HMONITOR h, HDC, LPRECT, LPARAM p) -> BOOL {
        MONITORINFOEXW mi{}; mi.cbSize = sizeof mi; GetMonitorInfoW(h, &mi);
        UINT dx = 96, dy = 96; GetDpiForMonitor(h, MDT_EFFECTIVE_DPI, &dx, &dy);
        ((std::vector<Mon>*)p)->push_back({h, mi.rcMonitor, mi.rcWork, dx / 96.f, mi.szDevice, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0});
        return TRUE;
    }, (LPARAM)&v);
    std::sort(v.begin(), v.end(), [](const Mon& a, const Mon& b) { return a.bounds.left != b.bounds.left ? a.bounds.left < b.bounds.left : a.bounds.top < b.bounds.top; });
    return v;
}
// One line per screen: which screen, where, how big, its scaling and whether it is the main one. Any change (a screen added or
// removed, scaling changed, screens rearranged, another screen made the main one) changes the line, and the bars are rebuilt.
ws MonSignatureOf(const std::vector<Mon>& mons) {
    std::vector<ws> parts; for (auto& m : mons) parts.push_back(Fmt(L"%s:%d,%d,%d,%d@%.2f%s;", m.device.c_str(), (int)m.bounds.left, (int)m.bounds.top, (int)m.bounds.right, (int)m.bounds.bottom, m.scale, m.primary ? L"*" : L""));
    std::sort(parts.begin(), parts.end()); ws s; for (auto& p : parts) s += p;   // the order Windows lists the screens in is not a change
    return s;
}
ws MonSignature() { return MonSignatureOf(Monitors()); }
ws ClassOf(HWND h) { wchar_t b[128]; int n = GetClassNameW(h, b, 128); return ws(b, n); }
ws ExePathOfPid(DWORD pid) {
    HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid); if (!p) return {};
    wchar_t b[1024]; DWORD n = 1024; ws r; if (QueryFullProcessImageNameW(p, 0, b, &n)) r.assign(b, n);
    CloseHandle(p); return r;
}

// ---------- Windows' own taskbar ----------
// Windows 11 draws its taskbar in a XAML panel (a DesktopWindowContentBridge child of Shell_TrayWnd) that Explorer builds a moment after
// the taskbar window appears. At sign-in DeskBar used to hide the taskbar before that panel existed, and Explorer never built it: on Quit or
// Uninstall the taskbar came back "shown" (visible, docked, auto-hide off) but drew nothing, and no show, redraw or auto-hide toggle brought it
// back, only an Explorer restart (proven on SotirisPC, 27 Nov). So: hide a taskbar only once its panel is there, and on Restore rebuild a
// taskbar that has none.
static bool IsWin11() {
    static const bool v = [] { using Fn = void(WINAPI*)(DWORD*, DWORD*, DWORD*); DWORD ma = 0, mi = 0, b = 0;
        if (auto f = (Fn)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetNtVersionNumbers")) f(&ma, &mi, &b);
        return ma >= 10 && (b & 0x0FFFFFFF) >= 22000; }();
    return v;
}
static bool IsExplorerPid(DWORD pid) {   // the owner of a real Windows taskbar window; DeskBar's own stand-in Shell_TrayWnd (tray.cpp) lives in the --run process
    static std::mutex mu; static std::unordered_map<DWORD, bool> seen;   // called every tick from two threads: look each pid up once
    std::lock_guard<std::mutex> lock(mu);
    if (auto it = seen.find(pid); it != seen.end()) return it->second;
    if (seen.size() > 64) seen.clear();   // pids are reused after Explorer restarts: keep it small
    bool ex = EqI(FileNameOf(ExePathOfPid(pid)), L"explorer.exe");
    seen[pid] = ex; return ex;
}
// Only Explorer's taskbars. Skipping just our own process was not enough: the supervisor found the --run process's stand-in
// Shell_TrayWnd and hid it ("popped up, hidden again (at 0,0,1,1)"), and --restore / the installer would "restore" it.
static std::vector<HWND> ExplorerTrays() {
    std::vector<HWND> v;   // FindWindowEx by class: cheap enough to run every tick (a full EnumWindows was not)
    for (const wchar_t* cls : {L"Shell_TrayWnd", L"Shell_SecondaryTrayWnd"})
        for (HWND h = nullptr; (h = FindWindowExW(nullptr, h, cls, nullptr)) != nullptr;) { DWORD pid; GetWindowThreadProcessId(h, &pid); if (IsExplorerPid(pid)) v.push_back(h); }
    return v;
}
HWND MainTray() { for (HWND h : ExplorerTrays()) if (ClassOf(h) == L"Shell_TrayWnd") return h; return nullptr; }
static bool HasPanel(HWND tray) { return FindWindowExW(tray, nullptr, L"Windows.UI.Composition.DesktopWindowContentBridge", nullptr) != nullptr; }
static uint64_t ProcessAgeMs(HWND h) {
    DWORD pid; GetWindowThreadProcessId(h, &pid); HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid); if (!p) return UINT64_MAX;
    FILETIME c, e, k, u; uint64_t age = UINT64_MAX;
    auto q = [](const FILETIME& f) { return ((uint64_t)f.dwHighDateTime << 32) | f.dwLowDateTime; };
    if (GetProcessTimes(p, &c, &e, &k, &u)) { FILETIME now; GetSystemTimeAsFileTime(&now); age = (q(now) - q(c)) / 10000; }
    CloseHandle(p); return age;
}
// May this taskbar be hidden yet? Windows 10 has no panel. After 30 s of Explorer it is never coming, and leaving the taskbar up would not bring it either.
static bool ReadyToHide(HWND h) { return !IsWin11() || HasPanel(h) || ProcessAgeMs(h) > 30000; }
static void SetAutoHide(bool on) {
    APPBARDATA abd{sizeof abd}; abd.hWnd = MainTray(); abd.lParam = on ? ABS_AUTOHIDE : ABS_ALWAYSONTOP;
    SHAppBarMessage(ABM_SETSTATE, &abd);
}
static std::atomic<bool> g_autoHideDue{false};   // Hide() asked for auto-hide while the taskbar was still being built: KeepHidden sets it once it is
// Windows' own taskbar used to be hidden again only by the 250 ms look: whenever Explorer showed it (sign-in, a display change, Explorer restarting, a game closing) it
// stayed on screen for up to a quarter of a second = a visible flash. Now the moment Explorer shows it, it is hidden again (a window event, a millisecond or two).
static std::atomic<bool> g_hold{false}; static HWINEVENTHOOK g_trayHook = nullptr;
static void CALLBACK TrayShown(HWINEVENTHOOK, DWORD, HWND h, LONG obj, LONG, DWORD, DWORD) {
    if (!g_hold || obj != OBJID_WINDOW || !h) return;
    wchar_t c[40] = L""; GetClassNameW(h, c, 40);
    if (!wcscmp(c, L"Shell_TrayWnd") || !wcscmp(c, L"Shell_SecondaryTrayWnd")) Explorer::KeepHidden();
}
void Explorer::Hide() {   // auto-hide is remembered by Windows: next sign-in its taskbar starts out of the way
    HWND t = MainTray();
    if (t && ReadyToHide(t)) { g_autoHideDue = false; SetAutoHide(true); } else g_autoHideDue = true;
    g_hold = true; if (!g_trayHook) g_trayHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, nullptr, TrayShown, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    KeepHidden();
}
void Explorer::KeepHidden() {
    static std::atomic<uint64_t> lastLog{0}, lastWait{0};   // the stand-in bar's thread calls this too
    for (HWND h : ExplorerTrays()) {
        if (!ReadyToHide(h)) { uint64_t n = Now(); if (n - lastWait > 5000) { lastWait = n; Log(L"Windows taskbar still being built: left alone until it is"); } continue; }
        if (g_autoHideDue && ClassOf(h) == L"Shell_TrayWnd" && g_autoHideDue.exchange(false)) SetAutoHide(true);
        RECT r{}; GetWindowRect(h, &r);
        if (IsWindowVisible(h)) { ShowWindowAsync(h, SW_HIDE); uint64_t n = Now(); if (n - lastLog > 5000) { lastLog = n; Log(L"Windows taskbar popped up, hidden again (at %d,%d,%d,%d)", (int)r.left, (int)r.top, (int)r.right, (int)r.bottom); } }
    }
}
static HWND WaitForTray(DWORD ms) { for (uint64_t end = Now() + ms; Now() < end; Sleep(100)) if (HWND t = MainTray()) return t; return MainTray(); }
static void ShowTrays() {
    SetAutoHide(false);
    for (HWND h : ExplorerTrays()) ShowWindowAsync(h, SW_SHOWNOACTIVATE);
    SendNotifyMessageW(HWND_BROADCAST, RegisterWindowMessageW(L"TaskbarCreated"), 0, 0);   // apps re-register their tray icons with Windows' own tray
}
// A taskbar hidden before Explorer built its panel can't draw again: restart Explorer so it builds a new one (what Task Manager > Restart does).
static void RebuildExplorer(HWND tray) {
    DWORD pid; GetWindowThreadProcessId(tray, &pid);
    HANDLE p = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pid);
    if (!p) { Log(L"Windows taskbar has no panel, but Explorer can't be restarted (%lu)", GetLastError()); return; }
    Log(L"Windows taskbar has no panel (hidden before Explorer built it): restarting Explorer");
    TerminateProcess(p, 1); WaitForSingleObject(p, 5000); CloseHandle(p);
    HWND t = WaitForTray(4000);   // Windows starts its shell again by itself (AutoRestartShell)
    if (!t) { STARTUPINFOW si{sizeof si}; PROCESS_INFORMATION pi{}; wchar_t win[MAX_PATH]; GetWindowsDirectoryW(win, MAX_PATH); ws cmd = ws(win) + L"\\explorer.exe";
        if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) { CloseHandle(pi.hProcess); CloseHandle(pi.hThread); }
        t = WaitForTray(10000); }
    for (uint64_t end = Now() + 8000; t && !HasPanel(t) && Now() < end; Sleep(100)) {}   // then its panel, before auto-hide is set off: the new taskbar reads it at start
    Log(L"Explorer restarted: taskbar %s", t ? (HasPanel(t) ? L"with its panel" : L"up, panel still missing") : L"NOT back");
}
void Explorer::Restore(bool rebuild) {   // always back to a visible, docked taskbar (a stale "auto-hide" must never survive a quit)
    g_hold = false;   // the taskbar is wanted again: stop hiding it
    ShowTrays();
    if (rebuild && IsWin11()) { HWND t = WaitForTray(1500); if (t && !HasPanel(t)) { RebuildExplorer(t); ShowTrays(); } }
    Log(L"Windows taskbar restored");
}
bool Dock::Register(HWND h, const RECT& mon, int hpx) {
    APPBARDATA abd{sizeof abd}; abd.hWnd = h; abd.uCallbackMessage = WM_APP + 0x55; UINT_PTR ok = SHAppBarMessage(ABM_NEW, &abd); Log(L"appbar register: %s", ok ? L"ok" : L"REFUSED"); Reserve(h, mon, hpx); return ok != 0;
}
void Dock::Reserve(HWND h, const RECT& mon, int hpx) {
    APPBARDATA abd{sizeof abd}; abd.hWnd = h; abd.uEdge = ABE_BOTTOM; abd.rc = {mon.left, mon.bottom - hpx, mon.right, mon.bottom};
    SHAppBarMessage(ABM_QUERYPOS, &abd);
    abd.rc = {mon.left, mon.bottom - hpx, mon.right, mon.bottom};   // QUERYPOS moves us above a dead bar's stale reservation (after a kill): always take the very bottom
    SHAppBarMessage(ABM_SETPOS, &abd);
}
void Dock::Remove(HWND h) { APPBARDATA abd{sizeof abd}; abd.hWnd = h; SHAppBarMessage(ABM_REMOVE, &abd); }

// A window covering a whole screen (game, video) hides that screen's bar. Scans from the top of the z-order down to the desktop;
// small windows floating above a full-screen video don't matter.
bool IsFullscreenOn(const RECT& mb, ws* who, bool barHidden) {
    struct Ctx { RECT mb; bool full; DWORD me; ws* who; bool barHidden; } c{mb, false, GetCurrentProcessId(), who, barHidden};
    EnumWindows([](HWND h, LPARAM p) -> BOOL {
        auto& c = *(Ctx*)p;
        if (!IsWindowVisible(h) || IsIconic(h)) return TRUE;
        DWORD pid; GetWindowThreadProcessId(h, &pid); if (pid == c.me) return TRUE;
        if (GetWindowLongPtrW(h, GWL_EXSTYLE) & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT)) return TRUE;   // click-through overlays are not a game or a video
        int cloaked = 0; if (SUCCEEDED(DwmGetWindowAttribute(h, DWMWA_CLOAKED, &cloaked, 4)) && cloaked) return TRUE;
        RECT r; if (!GetWindowRect(h, &r)) return TRUE;
        if (r.right <= c.mb.left || r.left >= c.mb.right || r.bottom <= c.mb.top || r.top >= c.mb.bottom) return TRUE;
        ws cls = ClassOf(h);
        if (cls == L"Progman" || cls == L"WorkerW" || cls == L"Shell_TrayWnd" || cls == L"Shell_SecondaryTrayWnd") return FALSE;
        if (!c.barHidden && IsZoomed(h) && (GetWindowLongPtrW(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) {   // only when deciding to hide, never to un-hide: with the bar hidden the work area is empty too, and a real full-screen Chrome would make the bar flash on and off, resizing the window each time. An ordinary maximized window: it only fills the screen while Windows' work area has lost our bar (after a rotation or a screen change)
            MONITORINFO mi{sizeof mi};   // ...and then hiding the bar would block the fix, which skips hidden bars: so leave it, the work-area upkeep repairs it within 3 s
            if (GetMonitorInfoW(MonitorFromRect(&c.mb, MONITOR_DEFAULTTONEAREST), &mi) && EqualRect(&mi.rcWork, &mi.rcMonitor)) return TRUE;
        }
        if (r.left <= c.mb.left && r.top <= c.mb.top && r.right >= c.mb.right && r.bottom >= c.mb.bottom
            &&r.left >= c.mb.left - 16 && r.top >= c.mb.top - 16 && r.right <= c.mb.right + 16 && r.bottom <= c.mb.bottom + 16) {   // must fit THIS screen: a window spanning several screens is not fullscreen on any
            c.full = true; if (c.who) { wchar_t t[80]{}; GetWindowTextW(h, t, 80); *c.who = cls + L" \"" + t + L"\" " + Lower(FileNameOf(ExePathOfPid(pid))); } return FALSE;
        }
        {   // a normal window that fills most of the screen in front of a full-screen one (Claude over a borderless game): what is behind it is not what you are looking at
            long long w = (long long)std::min(r.right, c.mb.right) - std::max(r.left, c.mb.left), hh = (long long)std::min(r.bottom, c.mb.bottom) - std::max(r.top, c.mb.top);
            if (w > 0 && hh > 0 && w * hh * 10 >= (long long)(c.mb.right - c.mb.left) * (c.mb.bottom - c.mb.top) * 6) return FALSE;
        }
        return TRUE;
    }, (LPARAM)&c);
    return c.full;
}

// ---------- launching ----------
// File Explorer is what the user replaced: while DeskDrawer is their folder handler (it registers itself in HKCU when "Open folders with DeskDrawer" is on), everything of ours that
// used to start explorer.exe (the Start button's File Explorer, a pinned File Explorer, "Open file location") opens DeskDrawer instead. Before, those opened Windows' own Explorer,
// whose This PC then opened a DeskDrawer window of its own for every drive you double-clicked.
ws DeskDrawerExe() {
    auto get = [](const wchar_t* key) -> ws { wchar_t b[1024]; DWORD n = sizeof b; return RegGetValueW(HKEY_CURRENT_USER, key, nullptr, RRF_RT_REG_SZ, nullptr, b, &n) == ERROR_SUCCESS ? ws(b) : ws(); };
    if (get(L"Software\\Classes\\Directory\\shell") != L"deskdrawer") return {};
    ws exe = ExeOfOpenCommand(get(L"Software\\Classes\\Directory\\shell\\deskdrawer\\command"));   // "C:\...\DeskDrawer.exe" "%1"
    return !exe.empty() && FileExists(exe) ? exe : ws();
}
ws ExeOfOpenCommand(const ws& cmd) {   // the program of a quoted open command, as DeskDrawer writes it (DefaultApp.cs): "C:\...\DeskDrawer.exe" "%1"
    if (cmd.size() > 2 && cmd[0] == L'"') { size_t e = cmd.find(L'"', 1); if (e != ws::npos && e > 1) return cmd.substr(1, e - 1); }
    return {};
}
// Only the plain requests are taken over: no arguments (open Explorer) and /select,"file" (open its folder with the file selected; DeskDrawer takes the file path itself).
// A folder path or a shell: place other than the ones DeskDrawer has pages for stays with Explorer.
bool ExplorerAsDeskDrawer(const ws& target, const ws& args, ws& arg) {
    if (!(Lower(FileNameOf(target)) == L"explorer.exe" || EqI(target, L"shell:AppsFolder\\Microsoft.Windows.Explorer"))) return false;
    if (args.empty()) { arg = L"shell:Home"; return true; }
    if (StartsI(args, L"/select,")) { arg = args.substr(8); arg.erase(std::remove(arg.begin(), arg.end(), L'"'), arg.end()); return !arg.empty(); }
    return false;
}
// The screen an app you start from DeskBar should open on: the screen of the open Start / Quick Settings, else the one under the pointer (the bar you clicked).
// Windows' own taskbar does the same; without it everything opened on the main screen, even from the bar on the second one.
static HMONITOR LaunchScreen() {
    if (HMONITOR m = RecentPanelScreen()) return m;
    POINT c; GetCursorPos(&c); return MonitorFromPoint(c, MONITOR_DEFAULTTOPRIMARY);
}
void Launch(const ws& target, const ws& args, bool admin, const ws& dir) {
    if (!admin) { ws arg; if (ExplorerAsDeskDrawer(target, args, arg)) { ws dd = DeskDrawerExe(); if (!dd.empty()) { Launch(dd, L"\"" + arg + L"\""); return; } } }
    HMONITOR screen = LaunchScreen();
    std::thread([=] {
        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        SHELLEXECUTEINFOW e{sizeof e}; e.fMask = SEE_MASK_FLAG_NO_UI | SEE_MASK_NOASYNC | SEE_MASK_HMONITOR; e.hMonitor = screen; e.lpFile = target.c_str();   // apps that let Windows pick their place open on that screen
        e.lpParameters = args.empty() ? nullptr : args.c_str(); e.lpDirectory = dir.empty() ? nullptr : dir.c_str();
        if (admin) e.lpVerb = L"runas"; e.nShow = SW_SHOWNORMAL;
        if (!ShellExecuteExW(&e)) Log(L"launch failed (%lu): \"%s\"", GetLastError(), target.c_str());   // quoted: a bug report blanks quoted names, and this can be a file of the user's
        CoUninitialize();
    }).detach();
}
void OpenProps(const ws& path) {
    std::thread([path] {
        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        SHELLEXECUTEINFOW e{sizeof e}; e.fMask = SEE_MASK_INVOKEIDLIST; e.lpVerb = L"properties"; e.lpFile = path.c_str(); e.nShow = SW_SHOW;
        ShellExecuteExW(&e); Sleep(60000); CoUninitialize();   // the property sheet dies with the thread
    }).detach();
}
// Show desktop, done by us: Explorer's own taskbar (hidden while DeskBar runs) ignores its show-desktop commands on this Windows build (tested:
// WM_COMMAND 407/419/416 do nothing), Shell.Application.ToggleDesktop() finds OUR stand-in Shell_TrayWnd, and a faked Win+D can be eaten by our
// Windows-key hook. So: minimise every taskbar window and remember them; the next press, while nothing is open, brings exactly those back in order.
static std::vector<HWND> g_putAway;   // top of the z-order first
void ToggleDesktop() {
    std::vector<HWND> open;
    if (auto snap = WinSnapshot()) for (auto& w : snap->list) if (IsWindow(w.h) && IsWindowVisible(w.h) && !IsIconic(w.h)) open.push_back(w.h);
    if (open.empty()) {
        for (auto it = g_putAway.rbegin(); it != g_putAway.rend(); ++it) if (IsWindow(*it) && IsIconic(*it)) ShowWindowAsync(*it, SW_RESTORE);   // bottom first, so the top one ends up on top
        if (!g_putAway.empty() && IsWindow(g_putAway.front())) ForceForeground(g_putAway.front());
        g_putAway.clear(); return;
    }
    g_putAway = open;
    for (HWND h : open) ShowWindowAsync(h, SW_MINIMIZE);
}
// The keys carry our own mark (the same one the input helper puts on what it sends, see kTag in hooks.cpp): the helper's keyboard hook lets marked keys straight
// through. Unmarked, a Windows-key shortcut we send (Win+K, Win+P, Win+X...) went through the hook's own Windows-key bookkeeping, as if you had pressed it.
void SendKeys(std::initializer_list<WORD> vks) {
    std::vector<INPUT> in; for (WORD v : vks) { INPUT i{}; i.type = INPUT_KEYBOARD; i.ki.wVk = v; i.ki.dwExtraInfo = 0xDB3DB3; in.push_back(i); }
    for (auto it = vks.end(); it != vks.begin();) { --it; INPUT i{}; i.type = INPUT_KEYBOARD; i.ki.wVk = *it; i.ki.dwFlags = KEYEVENTF_KEYUP; i.ki.dwExtraInfo = 0xDB3DB3; in.push_back(i); }
    SendInput((UINT)in.size(), in.data(), sizeof(INPUT));
}
void ForceForeground(HWND h) {
    if (IsHungAppWindow(h)) { if (IsIconic(h)) ShowWindowAsync(h, SW_RESTORE); SetForegroundWindow(h); return; }   // a "Not responding" app: a plain restore waits for it, and the bar froze with it
    if (IsIconic(h)) { ShowWindow(h, SW_RESTORE); if (IsIconic(h)) { SwitchToThisWindow(h, TRUE); return; } }   // admin apps and a waiting admin prompt refuse our restore (Windows guards higher-rights windows); Alt+Tab's call gets through
    if (SetForegroundWindow(h)) return;
    keybd_event(VK_F24, 0, 0, 0); keybd_event(VK_F24, 0, KEYEVENTF_KEYUP, 0);   // grants the right when Windows refuses
    SetForegroundWindow(h);
}
