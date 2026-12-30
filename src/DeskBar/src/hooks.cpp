#include "pch.h"
#include "app.h"

// The input helper ("--hooks <supervisorPid>"): a separate small process that owns the system-wide keyboard and mouse hooks. Those hooks
// sit in the path of EVERY key press and mouse move on the PC, so they must never live in a program that can stall. This one does
// nothing else, so it cannot: if the taskbar freezes or crashes, the keyboard and mouse carry on as normal. It tells the taskbar about
// the Windows key through a named event.
void TypeAheadBegin(); bool TypeAheadActive(); bool TypeAheadPress(UINT vk, UINT scan); bool TypeAheadSwallowed(UINT vk);
namespace {
const ULONG_PTR kTag = 0xDB3DB3;       // our own injected keys: the hook lets them through
HANDLE g_winKeyEv = nullptr; HHOOK g_kb = nullptr, g_ms = nullptr;
HANDLE g_clipKeyEv = nullptr, g_notifKeyEv = nullptr, g_snapKeyEv = nullptr; bool g_vSwallowed = false, g_nSwallowed = false, g_zSwallowed = false;
HANDLE g_numKeyEv[18] = {}; unsigned g_numSwallowed = 0;   // Win+1..9: one event each, and each again with Shift
// A held key repeats (first after up to ~1 s, then every ~30 ms) and each repeat toggled the panel shut and open again. True only for a fresh press.
struct HeldKey { uint64_t at = 0; bool Press() { uint64_t now = GetTickCount64(); bool fresh = !at || now - at > 1100; at = now; return fresh; } void Up() { at = 0; } } g_vKey, g_nKey, g_escKey, g_zKey, g_numKey[9];
bool g_winDown = false, g_comboUsed = false; uint64_t g_lastWinDown = 0; bool g_testInject = false;

void SendTagged(std::initializer_list<std::pair<WORD, bool>> keys) {   // (vk, isUp)
    std::vector<INPUT> in; for (auto& k : keys) { INPUT i{}; i.type = INPUT_KEYBOARD; i.ki.wVk = k.first; i.ki.dwFlags = k.second ? KEYEVENTF_KEYUP : 0; i.ki.dwExtraInfo = kTag; in.push_back(i); }
    SendInput((UINT)in.size(), in.data(), sizeof(INPUT));
}
bool Down(int vk) { return GetAsyncKeyState(vk) & 0x8000; }

// ---- Ctrl+V on the desktop ----
// With no icon selected, Explorer drops a keyboard paste onto a fixed, taken spot and (grid on) shoves the icons along (reproduced on the LG 2026-12-11).
// The shell's own "paste" command uses the first free spot, so that one case goes to it, in a throwaway process: a long copy must never run in here.
bool PasteToFreeSpot() {
    HWND fg = GetForegroundWindow(); ws c = ClassOf(fg); if (c != L"Progman" && c != L"WorkerW") return false;
    GUITHREADINFO gi{sizeof gi}; if (!GetGUIThreadInfo(GetWindowThreadProcessId(fg, nullptr), &gi) || ClassOf(gi.hwndFocus) != L"SysListView32") return false;   // not while renaming: an edit box has the focus
    DWORD_PTR selected = 1; if (!SendMessageTimeoutW(gi.hwndFocus, LVM_GETSELECTEDCOUNT, 0, 0, SMTO_ABORTIFHUNG, 50, &selected) || selected) return false;
    if (!IsClipboardFormatAvailable(CF_HDROP)) return false;
    wchar_t exe[MAX_PATH]; GetModuleFileNameW(nullptr, exe, MAX_PATH); ws cmd = Fmt(L"\"%s\" --pastedesktop", exe);
    STARTUPINFOW si{sizeof si}; PROCESS_INFORMATION pi{}; if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) return false;
    AllowSetForegroundWindow(pi.dwProcessId); CloseHandle(pi.hProcess); CloseHandle(pi.hThread); return true;   // so a "replace file?" question comes to the front
}

// ---- Windows key ----
LRESULT CALLBACK KbProc(int code, WPARAM w, LPARAM l) {
    if (code < 0) return CallNextHookEx(g_kb, code, w, l);
    auto* k = (KBDLLHOOKSTRUCT*)l;
    // F11 in a GLFW game (Minecraft Java): its own full screen makes the monitor go dark ~0.2 s each way (measured on the LG 2026-12-03, no mode change;
    // borderless never did). So F11 there becomes DeskMode's Ctrl+Alt+F borderless switch, and the game never sees it.
    // shortcut: matches GLFW windows only; add other game window classes here if they blink the same way.
    if (k->vkCode == VK_F11 && k->dwExtraInfo != kTag && S.dmF11Borderless && !Down(VK_CONTROL) && !Down(VK_MENU) && !Down(VK_SHIFT)) {
        static bool f11Held = false; wchar_t cls[16] = {};
        // Only when something owns Ctrl+Alt+F: if the shortcut is free (DeskBar's DeskMode hotkey not registered, old DeskMode not running) the game keeps its F11.
        // A window already frameless by its own doing (Minecraft's own full screen) keeps its F11 too, or it could never leave it.
        auto hotkeyOwned = [] { if (RegisterHotKey(nullptr, 0xD3F0, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 'F')) { UnregisterHotKey(nullptr, 0xD3F0); return false; } return GetLastError() == ERROR_HOTKEY_ALREADY_REGISTERED; };
        if (!f11Held && GetClassNameW(GetForegroundWindow(), cls, 16) && !wcscmp(cls, L"GLFW30") && CanToggleBorderless(GetForegroundWindow()) && hotkeyOwned()) {
            if (w == WM_KEYDOWN || w == WM_SYSKEYDOWN) { f11Held = true; SendTagged({{VK_CONTROL, false}, {VK_MENU, false}, {'F', false}, {'F', true}, {VK_MENU, true}, {VK_CONTROL, true}}); }
            return 1;
        }
        if (f11Held) { if (w == WM_KEYUP || w == WM_SYSKEYUP) f11Held = false; return 1; }   // key repeats and the release of an F11 we took
    }
    if (k->vkCode == 'V' && w == WM_KEYDOWN && k->dwExtraInfo != kTag && Down(VK_CONTROL) && !Down(VK_MENU) && !Down(VK_SHIFT) && !Down(VK_LWIN) && !Down(VK_RWIN) && PasteToFreeSpot()) return 1;
    bool clipKey = S.clipHistory && S.clipWinV;   // Win+V opens DeskBar's clipboard history (clipboard.cpp)
    bool notifKey = S.notifCentre;   // Win+N opens DeskBar's notifications centre (notifpanel.cpp)
    bool snapKey = S.snapLayouts;   // Win+Z opens DeskBar's snap layouts (snaplayouts.cpp)
    if (k->dwExtraInfo == kTag || (!S.winKeyOpensStart && !clipKey && !notifKey && !snapKey && !S.winNumberKeys)) return CallNextHookEx(g_kb, code, w, l);
    bool down = w == WM_KEYDOWN || w == WM_SYSKEYDOWN, up = w == WM_KEYUP || w == WM_SYSKEYUP; UINT vk = k->vkCode;
    // The Windows key's release can go unseen (Win+L hands it to the lock screen): every Z, V or N typed after that was taken as Windows key + letter
    if (g_winDown && down && vk != VK_LWIN && vk != VK_RWIN && !Down(VK_LWIN) && !Down(VK_RWIN)) g_winDown = false;
    if (vk == 'Z' && up) { g_zKey.Up(); if (g_zSwallowed) { g_zSwallowed = false; return 1; } }
    if (down && SnapKeyIsOurs(vk, g_winDown, Down(VK_CONTROL), Down(VK_MENU), Down(VK_SHIFT), snapKey)) {   // as for Win+V: Windows' own never opens
        g_comboUsed = true; g_zSwallowed = true; SendTagged({{0xE8, false}, {0xE8, true}});
        if (g_zKey.Press()) { AllowSetForegroundWindow(ASFW_ANY); if (g_snapKeyEv) SetEvent(g_snapKeyEv); }
        return 1;
    }
    if (vk == 'V' && up) g_vKey.Up(); if (vk == 'N' && up) g_nKey.Up(); if (vk == VK_ESCAPE && up) g_escKey.Up();
    if (vk == 'V' && up && g_vSwallowed) { g_vSwallowed = false; return 1; }   // the V of a Win+V we took: Windows never sees it
    if (vk == 'N' && up && g_nSwallowed) { g_nSwallowed = false; return 1; }   // and Win+N
    if (vk >= '1' && vk <= '9') {
        unsigned bit = 1u << (vk - '1');
        if (up) { g_numKey[vk - '1'].Up(); if (g_numSwallowed & bit) { g_numSwallowed &= ~bit; return 1; } }
        // the Win key must really be down now: a missed Win release (Win+L) must never eat a typed number
        if (down) {
            if (int n = NumKeyPin(vk, g_winDown && (Down(VK_LWIN) || Down(VK_RWIN)), Down(VK_CONTROL), Down(VK_MENU), S.winNumberKeys)) {
                g_comboUsed = true; g_numSwallowed |= bit; SendTagged({{0xE8, false}, {0xE8, true}});   // as for Win+V: no Start when Win is let go
                if (g_numKey[n - 1].Press()) { AllowSetForegroundWindow(ASFW_ANY); if (HANDLE ev = g_numKeyEv[n - 1 + (Down(VK_SHIFT) ? 9 : 0)]) SetEvent(ev); }
                return 1;
            }
            g_numSwallowed &= ~bit;   // this press reaches the app, so its release must too (the last one's may never have been seen)
        }
    }
    if (down && vk == 'N' && g_winDown && !notifKey && !Down(VK_CONTROL) && !Down(VK_MENU) && !Down(VK_SHIFT)) Log(L"Win+N left to Windows: the Notifications centre setting is off");
    if (down && NotifKeyIsOurs(vk, g_winDown, Down(VK_CONTROL), Down(VK_MENU), Down(VK_SHIFT), notifKey)) {
        bool repeat = !g_nKey.Press(); g_comboUsed = true; g_nSwallowed = true;
        if (!repeat) { Log(L"Win+N taken: opening the notifications centre"); SendTagged({{0xE8, false}, {0xE8, true}}); AllowSetForegroundWindow(ASFW_ANY); if (g_notifKeyEv) SetEvent(g_notifKeyEv); }
        return 1;
    }
    if (down && ClipKeyIsOurs(vk, g_winDown, Down(VK_CONTROL), Down(VK_MENU), Down(VK_SHIFT), clipKey)) {
        // Windows saw Win go down; a dummy key makes the coming Win-up a "Win+something", so neither Windows' Start nor its own Win+V opens
        g_comboUsed = true; g_vSwallowed = true; SendTagged({{0xE8, false}, {0xE8, true}});
        if (g_vKey.Press()) { AllowSetForegroundWindow(ASFW_ANY); if (g_clipKeyEv) SetEvent(g_clipKeyEv); }
        return 1;
    }
    if (vk == VK_LWIN || vk == VK_RWIN) {
        if (down) {   // held keys repeat every ~30 ms; a gap means a fresh press (even if we missed the last key-up)
            uint64_t now = GetTickCount64(); if (!g_winDown || now - g_lastWinDown > 700) { g_winDown = true; g_comboUsed = false; } g_lastWinDown = now;
            return CallNextHookEx(g_kb, code, w, l);
        }
        if (up && g_winDown) {
            g_winDown = false; bool injectedByOthers = !g_testInject && (k->flags & LLKHF_INJECTED);
            if (S.winKeyOpensStart && !g_comboUsed && !injectedByOthers && !Down(VK_LBUTTON) && !Down(VK_RBUTTON) && !Down(VK_MBUTTON)) {
                // Swallow this Win-up and replay it after a dummy key, so Windows sees "Win+something" and doesn't open its own Start. Then open ours.
                // Right here, not later: the replay must reach Windows before the next key press does.
                SendTagged({{0xE8, false}, {0xE8, true}, {(WORD)vk, true}});
                AllowSetForegroundWindow(ASFW_ANY); TypeAheadBegin(); SetEvent(g_winKeyEv);
                return 1;
            }
        }
        return CallNextHookEx(g_kb, code, w, l);
    }
    if (TypeAheadActive() && !g_winDown && !Down(VK_CONTROL) && !Down(VK_MENU)) {   // typing straight after the Windows key: keep the letters for Start's search box
        if (down && TypeAheadPress(vk, k->scanCode)) return 1;
        if (up && TypeAheadSwallowed(vk)) return 1;
    }
    if (g_winDown && down) g_comboUsed = true;
    if (S.winKeyOpensStart && vk == VK_ESCAPE && down && Down(VK_CONTROL) && !Down(VK_MENU) && !Down(VK_SHIFT) && !g_winDown) { if (g_escKey.Press()) SetEvent(g_winKeyEv); return 1; }   // Ctrl+Esc, the classic Start shortcut
    return CallNextHookEx(g_kb, code, w, l);
}

// ---- mouse bridge ----
// Moves the cursor between screens of different sizes at the SAME relative place: leave the Surface's right edge 30% down and arrive 30% down
// the LG's left edge. The cursor is kept clipped to its current screen; raw mouse input tells us when you keep pushing against an edge; once the
// push passes the threshold we jump to the proportional spot on the neighbour. Edge resistance stops aiming at scrollbars from throwing you over.
enum class Edge { None, Left, Right, Top, Bottom };
std::vector<RECT> g_mons; std::mutex g_mmu; bool g_haveClip = false; RECT g_ourClip{}; double g_pressure = 0; uint64_t g_pushStart = 0, g_lastPush = 0, g_lastRaw = 0, g_cooldown = 0; Edge g_pushEdge = Edge::None;
int g_lastHX = 0, g_lastHY = 0; DWORD g_mbTid = 0; const UINT WM_APPLY = WM_APP + 1;
bool Same(const RECT& a, const RECT& b) { return a.left == b.left && a.top == b.top && a.right == b.right && a.bottom == b.bottom; }
bool BridgeActive() { return S.mouseBridge && g_mons.size() > 1; }
void ReleaseClipLocked() { if (g_haveClip) { RECT c; GetClipCursor(&c); if (Same(c, g_ourClip)) ClipCursor(nullptr); } g_haveClip = false; }
void ReleaseClip() { std::lock_guard<std::mutex> l(g_mmu); ReleaseClipLocked(); }
void RefreshLayout() {
    std::vector<RECT> v; EnumDisplayMonitors(nullptr, nullptr, [](HMONITOR h, HDC, LPRECT, LPARAM p) -> BOOL { MONITORINFO mi{sizeof mi}; if (GetMonitorInfoW(h, &mi)) ((std::vector<RECT>*)p)->push_back(mi.rcMonitor); return TRUE; }, (LPARAM)&v);
    // g_mons belongs to the mouse thread: every mouse move reads it there (FindMon, Neighbour, the hook itself) without a lock. This is also called from the helper's
    // main loop when a screen is plugged or unplugged, and writing the list from there, under a move being handled, was a crash waiting in the one process that holds
    // every key press and mouse move. So another thread only hands the new list over; the mouse thread takes it in between two messages.
    if (!g_mbTid || GetCurrentThreadId() == g_mbTid) { std::lock_guard<std::mutex> l(g_mmu); g_mons = v; ReleaseClipLocked(); return; }   // layout changed: drop our clip, it is re-applied on the next move
    auto* hand = new std::vector<RECT>(std::move(v)); if (!PostThreadMessageW(g_mbTid, WM_APPLY, 0, (LPARAM)hand)) delete hand;
}
int FindMon(POINT p) {
    for (size_t i = 0; i < g_mons.size(); i++) if (PtInRect(&g_mons[i], p)) return (int)i;
    int best = -1; long long bd = LLONG_MAX;   // outside every screen (unclipped hook points): nearest
    for (size_t i = 0; i < g_mons.size(); i++) { long long cx = std::clamp(p.x, g_mons[i].left, g_mons[i].right - 1) - p.x, cy = std::clamp(p.y, g_mons[i].top, g_mons[i].bottom - 1) - p.y, d = cx * cx + cy * cy; if (d < bd) { bd = d; best = (int)i; } }
    return best;
}
int Neighbour(int ci, Edge e) {
    const RECT& c = g_mons[ci]; int best = -1; long long bg = LLONG_MAX;
    for (size_t i = 0; i < g_mons.size(); i++) {
        if ((int)i == ci) continue; const RECT& m = g_mons[i]; long long gap = LLONG_MAX;
        switch (e) { case Edge::Right: if (m.left >= c.right - 4) gap = m.left - c.right; break; case Edge::Left: if (m.right <= c.left + 4) gap = c.left - m.right; break;
                     case Edge::Bottom: if (m.top >= c.bottom - 4) gap = m.top - c.bottom; break; case Edge::Top: if (m.bottom <= c.top + 4) gap = c.top - m.bottom; break; default: break; }
        if (gap == LLONG_MAX) continue;
        bool overlaps = (e == Edge::Left || e == Edge::Right) ? m.top < c.bottom && m.bottom > c.top : m.left < c.right && m.right > c.left;   // prefer screens that sit beside this one
        long long sc = std::llabs(gap) + (overlaps ? 0 : 100000); if (sc < bg) { bg = sc; best = (int)i; }
    }
    return best;
}
bool EnsureClip(const RECT& cur) {   // keeps the cursor clipped to the current screen, unless another app (a game) has its own clip
    RECT c; GetClipCursor(&c); RECT full{GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN), GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN) + GetSystemMetrics(SM_CYVIRTUALSCREEN)};
    bool unclipped = Same(c, full), ours = g_haveClip && Same(c, g_ourClip); if (!unclipped && !ours) { g_haveClip = false; return false; }
    if (!Same(c, cur)) { RECT r = cur; ClipCursor(&r); g_ourClip = r; g_haveClip = true; } return true;
}
void Jump(const RECT& from, const RECT& to, Edge e, POINT p) {
    int nx, ny;
    if (e == Edge::Left || e == Edge::Right) { double f = (p.y - from.top) / (double)std::max(1L, from.bottom - from.top - 1); ny = to.top + (int)lround(std::clamp(f, 0.0, 1.0) * (to.bottom - to.top - 1)); nx = e == Edge::Right ? to.left + 1 : to.right - 2; }
    else { double f = (p.x - from.left) / (double)std::max(1L, from.right - from.left - 1); nx = to.left + (int)lround(std::clamp(f, 0.0, 1.0) * (to.right - to.left - 1)); ny = e == Edge::Bottom ? to.top + 1 : to.bottom - 2; }
    std::lock_guard<std::mutex> l(g_mmu); RECT clip = to; ClipCursor(&clip); g_ourClip = clip; g_haveClip = true; SetCursorPos(nx, ny); g_lastHX = nx; g_lastHY = ny;
}
// The window in front fills this whole screen with no title bar (a game, a full-screen video): the cursor must not leave it.
bool FullscreenFront(const RECT& mon) {
    HWND h = GetForegroundWindow(); RECT r; if (!h || !GetWindowRect(h, &r) || (GetWindowLongPtrW(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) return false;
    return r.left <= mon.left && r.top <= mon.top && r.right >= mon.right && r.bottom >= mon.bottom;
}
// The bottom row of a screen, where the bar sits: pushing sideways there means aiming at a corner button, not leaving the screen.
bool InBarRow(const RECT& mon, POINT p) {
    UINT dx = 96, dy = 96; GetDpiForMonitor(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), MDT_EFFECTIVE_DPI, &dx, &dy);
    return p.y >= mon.bottom - MulDiv(56, (int)dy, 96);
}
void Process(POINT p, int dx, int dy, bool fromRaw) {
    if (!BridgeActive()) { if (g_haveClip) ReleaseClip(); return; }
    POINT at = p; if (!fromRaw) GetCursorPos(&at);   // the hook's point can lie past the game's cursor lock, on the next screen: locking the cursor to THAT screen pulled it out of games (proven 2026-12-11)
    int ci = FindMon(at); if (ci < 0) return; RECT cur = g_mons[ci];
    { std::lock_guard<std::mutex> l(g_mmu); if (!EnsureClip(cur)) { g_pressure = 0; return; } }
    uint64_t now = GetTickCount64(); if (now < g_cooldown) return;
    Edge edge = Edge::None; double amount = 0;
    if (fromRaw) {
        if (p.x >= cur.right - 1 && dx > 0) { edge = Edge::Right; amount = dx; } else if (p.x <= cur.left && dx < 0) { edge = Edge::Left; amount = -dx; }
        else if (p.y >= cur.bottom - 1 && dy > 0) { edge = Edge::Bottom; amount = dy; } else if (p.y <= cur.top && dy < 0) { edge = Edge::Top; amount = -dy; }
    } else {   // hook points may be clamped at the edge; count steady events at the edge as pushing
        if (p.x >= cur.right - 1 && abs(dy) <= 3) { edge = Edge::Right; amount = std::max<double>(3, p.x - (cur.right - 1)); } else if (p.x <= cur.left && abs(dy) <= 3) { edge = Edge::Left; amount = std::max<double>(3, cur.left - p.x); }
        else if (p.y >= cur.bottom - 1 && abs(dx) <= 3) { edge = Edge::Bottom; amount = std::max<double>(3, p.y - (cur.bottom - 1)); } else if (p.y <= cur.top && abs(dx) <= 3) { edge = Edge::Top; amount = std::max<double>(3, cur.top - p.y); }
    }
    if ((edge == Edge::Left || edge == Edge::Right) && InBarRow(cur, p)) edge = Edge::None;   // the bar's corners (Show desktop, Start) must stay clickable
    if (edge == Edge::None) { if (now - g_lastPush > 200) g_pressure = 0; return; }
    int ni = Neighbour(ci, edge); if (ni < 0) { g_pressure = 0; return; }
    if (FullscreenFront(cur)) {   // a game filling this screen, mid-play: the cursor stays on it. In its menus (cursor shown) it may cross like anywhere else (2026-12-06)
        CURSORINFO cinfo{sizeof cinfo}; bool shown = GetCursorInfo(&cinfo) && (cinfo.flags & CURSOR_SHOWING) && cinfo.hCursor;
        static int lastShown = -1; if (lastShown != (int)shown) { lastShown = shown; Log(L"mouse bridge: full-screen window in front, cursor %s", shown ? L"shown (menu): may cross" : L"hidden (playing): kept on its screen"); }
        if (!shown) { g_pressure = 0; return; }
    }
    if (edge != g_pushEdge || now - g_lastPush > 250) { g_pressure = 0; g_pushStart = now; }
    g_pushEdge = edge; g_lastPush = now; g_pressure += amount;
    double counts; uint64_t ms; switch (S.edgeResistance) { case 0: counts = 0; ms = 0; break; case 1: counts = 14; ms = 60; break; case 3: counts = 90; ms = 320; break; default: counts = 38; ms = 150; }
    bool cross = g_pressure >= counts || (now - g_pushStart >= ms && g_pressure >= counts * 0.35); if (!cross) return;
    Jump(cur, g_mons[ni], edge, p); g_pressure = 0; g_pushEdge = Edge::None; g_cooldown = now + 90;
}
LRESULT CALLBACK MsProc(int code, WPARAM w, LPARAM l) {   // fallback for devices that don't produce raw input (some touchpads)
    if (code >= 0 && w == WM_MOUSEMOVE) {
        auto* m = (MSLLHOOKSTRUCT*)l;
        if (!(m->flags & LLMHF_INJECTED) && GetTickCount64() - g_lastRaw > 120) { int dx = m->pt.x - g_lastHX, dy = m->pt.y - g_lastHY; g_lastHX = m->pt.x; g_lastHY = m->pt.y; Process(m->pt, dx, dy, false); }
    }
    return CallNextHookEx(g_ms, code, w, l);
}
void ApplyHook() {   // the mouse hook only exists while two or more screens are connected: with one there is nothing to bridge
    bool want = g_mons.size() > 1;
    if (want && !g_ms) g_ms = SetWindowsHookExW(WH_MOUSE_LL, MsProc, g_inst, 0); else if (!want && g_ms) { UnhookWindowsHookEx(g_ms); g_ms = nullptr; ReleaseClip(); }
}
LRESULT CALLBACK MbWnd(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_INPUT) {
        RAWINPUT raw; UINT sz = sizeof raw;
        if (GetRawInputData((HRAWINPUT)l, RID_INPUT, &raw, &sz, sizeof(RAWINPUTHEADER)) != (UINT)-1 && raw.header.dwType == RIM_TYPEMOUSE && !(raw.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE)) {   // relative only; pen/touch are absolute
            if (raw.data.mouse.lLastX || raw.data.mouse.lLastY) { g_lastRaw = GetTickCount64(); POINT p; GetCursorPos(&p); Process(p, raw.data.mouse.lLastX, raw.data.mouse.lLastY, true); }
        }
    }
    return DefWindowProcW(h, m, w, l);
}
void MouseThread() {
    g_mbTid = GetCurrentThreadId(); SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST); RefreshLayout();
    WNDCLASSW wc{}; wc.lpfnWndProc = MbWnd; wc.hInstance = g_inst; wc.lpszClassName = L"DB3.MouseBridge"; RegisterClassW(&wc);
    HWND h = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_inst, nullptr);
    RAWINPUTDEVICE rid{1, 2, RIDEV_INPUTSINK, h}; if (!RegisterRawInputDevices(&rid, 1, sizeof rid)) Log(L"MouseBridge: raw input registration failed %lu", GetLastError());
    ApplyHook(); MSG m;
    while (GetMessageW(&m, nullptr, 0, 0) > 0) {
        if (m.message == WM_APPLY && !m.hwnd) { if (auto* hand = (std::vector<RECT>*)m.lParam) { { std::lock_guard<std::mutex> l(g_mmu); g_mons = std::move(*hand); ReleaseClipLocked(); } delete hand; } ApplyHook(); continue; }
        TranslateMessage(&m); DispatchMessageW(&m);
    }
}
void KeyThread() {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
    // If the hook cannot be installed (or the message loop ends) this thread used to just exit and the Win key stayed dead until DeskBar was restarted: the supervisor only checks that this
    // process is alive. Now it keeps trying every 2 s, for ever, and says so in the log (the first failure, then once a minute).
    for (int fails = 0;; ) {
        g_kb = SetWindowsHookExW(WH_KEYBOARD_LL, KbProc, g_inst, 0);
        if (!g_kb) { if (fails++ % 30 == 0) Log(L"WinKeyHook: SetWindowsHookEx failed %lu, trying again every 2 s (try %d)", GetLastError(), fails); Sleep(2000); continue; }
        if (fails) Log(L"WinKeyHook: installed after %d failed tries", fails);
        fails = 0;
        MSG m; while (GetMessageW(&m, nullptr, 0, 0) > 0) { TranslateMessage(&m); DispatchMessageW(&m); }
        Log(L"WinKeyHook: message loop ended, installing the hook again"); UnhookWindowsHookEx(g_kb); g_kb = nullptr; Sleep(500);
    }
}
}

// Self-test: the Windows key's release was never seen (Win+L hands it to the lock screen), so the helper still thinks it is down. Z, V and N typed then are just letters.
bool HooksStaleWinTest(ws& detail) {
    bool snap = S.snapLayouts, hist = S.clipHistory, winv = S.clipWinV, notif = S.notifCentre; S.snapLayouts = S.clipHistory = S.clipWinV = S.notifCentre = true;
    bool ok = !Down(VK_LWIN) && !Down(VK_RWIN);
    for (DWORD vk : {'Z', 'V', 'N'}) {
        g_winDown = true; KBDLLHOOKSTRUCT k{}; k.vkCode = vk;
        LRESULT down = KbProc(0, WM_KEYDOWN, (LPARAM)&k), up = KbProc(0, WM_KEYUP, (LPARAM)&k);
        if (down || up) { ok = false; detail += Fmt(L"%c swallowed; ", (wchar_t)vk); }
    }
    g_winDown = g_comboUsed = g_vSwallowed = g_nSwallowed = g_zSwallowed = false; g_zKey.Up(); g_vKey.Up(); g_nKey.Up();
    S.snapLayouts = snap; S.clipHistory = hist; S.clipWinV = winv; S.notifCentre = notif; return ok;
}

// "--pastedesktop": the desktop's right-click Paste, then stay alive until the shell's copy has finished.
int RunDesktopPaste() {
    if (FAILED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED))) return 1;
    long refs = 0; IUnknown* ref = nullptr; if (SUCCEEDED(SHCreateThreadRef(&refs, &ref))) SHSetInstanceExplorer(ref);
    PIDLIST_ABSOLUTE desk = nullptr; bool ok = false;
    if (SUCCEEDED(SHGetKnownFolderIDList(FOLDERID_Desktop, 0, nullptr, &desk))) {
        SHELLEXECUTEINFOW x{sizeof x}; x.fMask = SEE_MASK_INVOKEIDLIST | SEE_MASK_NOASYNC; x.lpVerb = L"paste"; x.lpIDList = desk; x.nShow = SW_SHOWNORMAL;
        ok = ShellExecuteExW(&x); CoTaskMemFree(desk);
    }
    if (ref) { SHSetInstanceExplorer(nullptr); ref->Release(); MSG m; while (refs > 0 && GetMessageW(&m, nullptr, 0, 0) > 0) { TranslateMessage(&m); DispatchMessageW(&m); } }
    return ok ? 0 : 1;
}

int RunHooks(DWORD parentPid) {
    HANDLE single = CreateMutexW(nullptr, TRUE, N_HOOKS); if (GetLastError() == ERROR_ALREADY_EXISTS) return 0; (void)single;
    LogInit(false); LoadSettings(); Boot(Fmt(L"helper main (parent %lu)", parentPid).c_str());
    wchar_t e[8]; g_testInject = GetEnvironmentVariableW(L"DB3_TEST_INJECT", e, 8) && e[0] == L'1';   // test injection is ignored unless this is set
    g_winKeyEv = CreateEventW(nullptr, FALSE, FALSE, N_WINKEY); g_clipKeyEv = CreateEventW(nullptr, FALSE, FALSE, N_CLIPKEY); g_notifKeyEv = CreateEventW(nullptr, FALSE, FALSE, N_NOTIFKEY); g_snapKeyEv = CreateEventW(nullptr, FALSE, FALSE, N_SNAPKEY);
    for (int i = 0; i < 18; i++) g_numKeyEv[i] = CreateEventW(nullptr, FALSE, FALSE, Fmt(L"%s%d", N_NUMKEY, i).c_str());
    std::thread(KeyThread).detach(); std::thread(MouseThread).detach();
    HANDLE parent = parentPid ? OpenProcess(SYNCHRONIZE, FALSE, parentPid) : nullptr; ws sig = MonSignature(); int n = 0;
    for (;;) {
        Sleep(1000);
        if (parentPid && (!parent || WaitForSingleObject(parent, 0) == WAIT_OBJECT_0)) { Log(L"input helper: parent gone, exiting"); ReleaseClip(); Sleep(150); return 0; }
        if (++n % 3 == 0) SettingsFileChanged();                   // picks up changes made in the settings window
        ws now = MonSignature(); if (now != sig) { sig = now; RefreshLayout(); }
    }
}

// The Windows key reached the bar. The helper is now holding back what you type for Start's search box, and only an opening Start ever takes it:
// when this press closed Start (or opened nothing) let go at once, or the keys vanish for 2.5 s.
void StartKeyPressed() { TogglePanel(Panel::Start, nullptr); if (OpenPanel() != Panel::Start) TypeAheadEnd(); }
// UI side: turn the helper's Windows-key event into "toggle Start"; start the helper if nobody has (the supervisor normally does)
void HooksEnsure(DWORD parentPid) {
    HANDLE m = OpenMutexW(SYNCHRONIZE, FALSE, N_HOOKS); if (m) { CloseHandle(m); return; }
    wchar_t exe[MAX_PATH]; GetModuleFileNameW(nullptr, exe, MAX_PATH); ws cmd = Fmt(L"\"%s\" --hooks %lu", exe, parentPid);
    STARTUPINFOW si{sizeof si}; PROCESS_INFORMATION pi{}; if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) { CloseHandle(pi.hProcess); CloseHandle(pi.hThread); }
}
void HooksListen() {
    std::thread([] {
        HANDLE ev[22] = {CreateEventW(nullptr, FALSE, FALSE, N_WINKEY), CreateEventW(nullptr, FALSE, FALSE, N_CLIPKEY), CreateEventW(nullptr, FALSE, FALSE, N_NOTIFKEY)};
        for (int i = 0; i < 18; i++) ev[3 + i] = CreateEventW(nullptr, FALSE, FALSE, Fmt(L"%s%d", N_NUMKEY, i).c_str());
        ev[21] = CreateEventW(nullptr, FALSE, FALSE, N_SNAPKEY);
        for (;;) { DWORD r = WaitForMultipleObjects(22, ev, FALSE, INFINITE); if (r >= WAIT_OBJECT_0 + 3 && r < WAIT_OBJECT_0 + 21) { int i = (int)(r - WAIT_OBJECT_0) - 3; UiPost([i] { PinHotkey(i % 9 + 1, i >= 9); }); } else if (r == WAIT_OBJECT_0) UiPost(StartKeyPressed); else if (r == WAIT_OBJECT_0 + 1) UiPost([] { TogglePanel(Panel::Clip, nullptr); }); else if (r == WAIT_OBJECT_0 + 2) UiPost([] { TogglePanel(Panel::Notif, nullptr); }); else if (r == WAIT_OBJECT_0 + 21) UiPost(SnapPickerKey); else Sleep(100); }
    }).detach();
}
