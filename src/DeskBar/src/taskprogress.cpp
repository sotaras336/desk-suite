#include "pch.h"
#include "bar.h"

// Download and copy progress on the app buttons (Settings > Taskbar, off by default).
// Apps report it with ITaskbarList3, which finds the window called "Shell_TrayWnd" and sends to the window named in that window's
// "TaskbandHWND" property. DeskBar's stand-in Shell_TrayWnd (tray.cpp) names one of ours there while the setting is on.
// That window lives on its own thread: the sending app can be left waiting for the answer, so a busy bar must never hold up a
// download or a copy. The thread only notes the numbers; the UI thread repaints the buttons when the whole percent changes.
namespace {
enum { kNone = 0, kBusy = 1, kNormal = 2, kError = 4, kPaused = 8 };   // ITaskbarList3's TBPF_ flags
constexpr UINT kMsgValue = WM_USER + 64, kMsgState = WM_USER + 65;     // wParam = the app's window; lParam = 0..0xFFFE, or a flag above
constexpr int kFull = 0xFFFE;
struct Prog { int state = kNone, value = 0; };
typedef std::map<HWND, Prog> ProgMap;
std::mutex g_mu; ProgMap g_prog; std::atomic<bool> g_posted{false}; std::atomic<HWND> g_band{nullptr};
HWND g_tray = nullptr; UINT_PTR g_anim = 0;

// 0 = nothing to redraw, 1 = the bar moved, 2 = it appeared, changed colour or went
int Note(ProgMap& m, HWND w, UINT msg, LPARAM l) {
    auto it = m.find(w); Prog p = it == m.end() ? Prog{} : it->second, old = p;
    if (msg == kMsgValue) { p.value = (int)std::clamp<LPARAM>(l, 0, kFull); if (p.state == kNone || p.state == kBusy) p.state = kNormal; }
    else { int s = (int)l; p.state = s & kError ? kError : s & kPaused ? kPaused : s & kNormal ? kNormal : s & kBusy ? kBusy : kNone; }
    if (p.state == kNone) { if (it == m.end()) return 0; m.erase(it); return 2; }
    m[w] = p;
    return p.state != old.state ? 2 : p.value * 100 / kFull != old.value * 100 / kFull ? 1 : 0;
}
// One answer for a button with several windows: an error shows over a pause, a pause over running; running ones are averaged.
bool Sum(const ProgMap& m, const std::vector<WinInfo>& wins, int& state, float& frac) {
    state = kNone; frac = 0; int running = 0; float sum = 0;
    auto rank = [](int s) { return s == kError ? 4 : s == kPaused ? 3 : s == kNormal ? 2 : s == kBusy ? 1 : 0; };
    for (auto& [h, p] : m) {
        bool mine = false; HWND owner = GetAncestor(h, GA_ROOTOWNER);   // progress on a dialog shows on its app's button
        for (auto& w : wins) if (w.h == h || (owner && w.h == owner)) { mine = true; break; }
        if (!mine) continue;
        float f = p.value / (float)kFull;
        if (p.state == kNormal) { sum += f; running++; }
        if (rank(p.state) > rank(state)) { state = p.state; frac = f; }
    }
    if (state == kNormal && running) frac = sum / running;
    return state != kNone;
}
void Repaint(bool moving = false) {
    bool busy = false;
    { std::lock_guard<std::mutex> l(g_mu);
      for (auto it = g_prog.begin(); it != g_prog.end();) if (!IsWindow(it->first)) it = g_prog.erase(it); else { busy |= it->second.state == kBusy; ++it; } }
    // for the moving bar only a button that shows one is redrawn: a window hidden while "working" used to redraw the bar 20 times a second for nothing
    for (auto* b : AllBars()) for (auto* t : b->btns) { int s; float f; if (!moving || (TaskProgressFor(t->e.wins, s, f) && s == kBusy)) t->Invalidate(); }
    if (busy && !g_anim) g_anim = UiTimer(50, [] { Repaint(true); });   // the "working, no percentage" bar moves
    else if (!busy && g_anim) { UiKillTimer(g_anim); g_anim = 0; }
}
void Changed() { if (!g_posted.exchange(true)) UiPost([] { g_posted = false; Repaint(); }); }
LRESULT CALLBACK BandProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == kMsgValue || m == kMsgState) {
        int r; { std::lock_guard<std::mutex> lk(g_mu); r = Note(g_prog, (HWND)w, m, l); }
        if (r == 2) { DWORD pid = 0; GetWindowThreadProcessId((HWND)w, &pid); Log(L"taskbar progress: %s %s %d", FileNameOf(ExePathOfPid(pid)).c_str(), m == kMsgState ? L"state" : L"value", (int)l); }
        if (r) Changed();
        return 0;
    }
    return DefWindowProcW(h, m, w, l);   // the rest of ITaskbarList (add/remove tab, thumbnails, overlay badges) is not handled
}
HWND Band() {
    if (g_band) return g_band;
    HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::thread([ready] {
        WNDCLASSEXW wc{sizeof wc}; wc.lpfnWndProc = BandProc; wc.hInstance = g_inst; wc.lpszClassName = L"DeskBarTaskband"; RegisterClassExW(&wc);
        HWND h = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_inst, nullptr);
        if (h) { ChangeWindowMessageFilterEx(h, kMsgValue, MSGFLT_ALLOW, nullptr); ChangeWindowMessageFilterEx(h, kMsgState, MSGFLT_ALLOW, nullptr); }   // apps in a sandbox too
        g_band = h; SetEvent(ready);
        MSG msg; while (GetMessageW(&msg, nullptr, 0, 0) > 0) DispatchMessageW(&msg);
    }).detach();
    WaitForSingleObject(ready, 2000); CloseHandle(ready);
    return g_band;
}
}

// Names (or un-names) our window on the stand-in tray window, to match the setting.
void TaskProgressApply() {
    if (g_tray && S.taskProgress) { if (HWND b = Band()) { SetPropW(g_tray, L"TaskbandHWND", b); Log(L"taskbar progress: on"); } return; }
    if (g_tray && RemovePropW(g_tray, L"TaskbandHWND")) Log(L"taskbar progress: off");
    { std::lock_guard<std::mutex> l(g_mu); g_prog.clear(); }
    Repaint();
}
// tray.cpp: the stand-in tray window was made (its handle) or is about to go (null)
void TaskProgressAttach(HWND tray) { if (!tray && g_tray) RemovePropW(g_tray, L"TaskbandHWND"); g_tray = tray; if (tray) TaskProgressApply(); }
bool TaskProgressFor(const std::vector<WinInfo>& wins, int& state, float& frac) {
    if (!S.taskProgress || wins.empty()) return false;
    std::lock_guard<std::mutex> l(g_mu); return Sum(g_prog, wins, state, frac);
}

bool TaskProgressSelfTest(ws& detail) {
    ws bad; auto expect = [&](bool ok, const wchar_t* what) { if (!ok && bad.empty()) bad = what; };
    auto make = [] { return CreateWindowExW(0, L"STATIC", L"", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, g_inst, nullptr); };
    HWND a = make(), b = make(), other = make(); std::vector<WinInfo> wins(2); wins[0].h = a; wins[1].h = b;
    ProgMap m; int st = 0; float f = 0;
    expect(!Sum(m, wins, st, f) && Note(m, a, kMsgState, kNone) == 0, L"nothing shows without progress");
    expect(Note(m, a, kMsgValue, kFull / 2) == 2 && Sum(m, wins, st, f) && st == kNormal && fabsf(f - 0.5f) < 0.01f, L"a value alone starts a running bar");
    expect(Note(m, a, kMsgValue, kFull / 2 + 10) == 0 && Note(m, a, kMsgValue, kFull * 3 / 4) == 1, L"redraw only when the percent moves");
    Note(m, b, kMsgValue, kFull / 4); Sum(m, wins, st, f); expect(st == kNormal && fabsf(f - 0.5f) < 0.01f, L"two running windows are averaged");
    Note(m, b, kMsgState, kPaused); Sum(m, wins, st, f); expect(st == kPaused && fabsf(f - 0.25f) < 0.01f, L"a pause shows over running");
    Note(m, a, kMsgState, kError); Sum(m, wins, st, f); expect(st == kError, L"an error shows over a pause");
    expect(Note(m, a, kMsgState, kNone) == 2 && Note(m, b, kMsgState, kNone) == 2 && !Sum(m, wins, st, f), L"no-progress clears");
    Note(m, other, kMsgValue, 100); expect(!Sum(m, wins, st, f), L"another app's progress stays off this button");
    {   // the real window on its own thread, as an app calls it
        HWND band = Band(); expect(band != nullptr, L"the taskband window starts");
        if (band) {
            SendMessageW(band, kMsgState, (WPARAM)a, kBusy);
            { std::lock_guard<std::mutex> l(g_mu); expect(g_prog.count(a) && g_prog[a].state == kBusy, L"a state message arrives"); }
            SendMessageW(band, kMsgState, (WPARAM)a, kNone);
            { std::lock_guard<std::mutex> l(g_mu); expect(!g_prog.count(a), L"and clears"); }
        }
    }
    DestroyWindow(a); DestroyWindow(b); DestroyWindow(other);
    detail = bad.empty() ? ws(L"state and value rules, several windows, the taskband window") : bad; return bad.empty();
}
