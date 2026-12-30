#include "pch.h"
#include "bar.h"
#include "flyout.h"
#include <dbt.h>

// The notification area. Apps announce their icons by sending a message to the window called "Shell_TrayWnd"; we create our own window
// with that name (above Windows' hidden one), ask every app to re-announce itself ("TaskbarCreated"), draw their icons on our bars and
// forward clicks. Taskbar progress comes to this window too (taskprogress.cpp); overlay badges are not handled.
namespace {
struct TrayIcon {
    HWND hwnd = nullptr; UINT id = 0; GUID guid{}; UINT callback = 0; HICON hicon = nullptr; ws tip, exe; bool hidden = false, eject = false; UINT version = 0; ImgP img;   // eject: the bar's own "safely remove" icon, no app behind it
    ws Key() const { if (guid != GUID{}) { wchar_t b[64]; StringFromGUID2(guid, b, 64); return b; } return Fmt(L"%p:%u", hwnd, id); }
};
std::vector<std::shared_ptr<TrayIcon>> g_icons; HWND g_wnd = nullptr; UINT g_wmTaskbarCreated, g_wmShellHook; bool g_changePending = false;
struct CopyData { ULONG_PTR dwData; DWORD cbData; void* lpData; };

HICON IconOf(DWORD v) { return (HICON)(INT_PTR)(int)v; }   // HICON/HWND are 32-bit significant, sign-extended
// Windows' own volume/network/battery icons (fixed GUIDs, seen 2026-12-08), its "safely remove hardware" icon (…78) and Explorer's Bluetooth icon: the bar has its own, so never list them.
bool IsWindowsOwn(const GUID& g, HWND h) {
    static const GUID base = {0x7820AE70, 0x23E3, 0x4229, {0x82, 0xC1, 0xE4, 0x1C, 0xB6, 0x7D, 0x5B, 0x9C}};
    if (!memcmp(&g.Data2, &base.Data2, sizeof(GUID) - 4) && ((g.Data1 >= 0x7820AE73 && g.Data1 <= 0x7820AE75) || g.Data1 == 0x7820AE78)) return true;
    wchar_t cls[64] = L""; GetClassNameW(h, cls, 64); return !wcscmp(cls, L"BluetoothNotificationAreaIconWindowClass");
}
bool IsPromoted(const TrayIcon& i) { for (auto& p : S.promotedTrayIcons) if (EqI(p, i.exe)) return true; return false; }

void EjectSync(); void EjectShow();
void QueueChanged() {   // icons change in bursts: never rebuild inside the message another program is waiting on
    if (g_changePending) return; g_changePending = true;
    UiOnce(60, [] { g_changePending = false; TrayRefresh(); });
}
bool HandleNotify(const BYTE* p, DWORD size) {
    if (size < 8 + 24) return false;
    auto U = [&](int off) -> DWORD { return off + 4 <= (int)size ? *(const DWORD*)(p + off) : 0; };
    const int N = 8; DWORD op = U(4); HWND hwnd = (HWND)(INT_PTR)(int)U(N + 4); UINT id = U(N + 8), flags = U(N + 12);
    GUID guid{}; if ((flags & NIF_GUID) && N + 936 + 16 <= (int)size) memcpy(&guid, p + N + 936, 16);
    TrayIcon probe; probe.hwnd = hwnd; probe.id = id; probe.guid = guid; ws key = probe.Key();
    auto it = std::find_if(g_icons.begin(), g_icons.end(), [&](auto& i) { return i->Key() == key; });
    switch (op) {
    case NIM_ADD: case NIM_MODIFY: {
        bool isNew = it == g_icons.end(); if (isNew && IsWindowsOwn(guid, hwnd)) return true;
        std::shared_ptr<TrayIcon> ic = isNew ? std::make_shared<TrayIcon>() : *it;
        if (isNew) { ic->hwnd = hwnd; ic->id = id; ic->guid = guid; DWORD pid = 0; GetWindowThreadProcessId(hwnd, &pid); ic->exe = ExePathOfPid(pid); }
        if (flags & NIF_MESSAGE) ic->callback = U(N + 16);
        if (flags & NIF_ICON) { HICON h = IconOf(U(N + 20)); ic->hicon = h; ic->img = ImgFromHIcon(h, 32); }   // always redrawn: an app can reuse the same handle for a new picture (one handle number is no proof of the same picture)
        if ((flags & NIF_TIP) && N + 24 + 256 <= (int)size) { ic->tip.assign((const wchar_t*)(p + N + 24), wcsnlen((const wchar_t*)(p + N + 24), 128)); }
        if (flags & NIF_STATE) { DWORD st = U(N + 280), mask = U(N + 284); if (mask & NIS_HIDDEN) ic->hidden = (st & NIS_HIDDEN) != 0; }
        if (ic->tip.size() > 127) ic->tip.resize(127);
        if (isNew) { g_icons.push_back(ic); wchar_t cls[64] = L""; GetClassNameW(hwnd, cls, 64); Log(L"tray +%s \"%s\" promoted=%d key=%s class=%s", FileNameOf(ic->exe).c_str(), ic->tip.c_str(), (int)IsPromoted(*ic), ic->Key().c_str(), cls); }
        break; }
    case NIM_DELETE: if (it == g_icons.end()) return false; g_icons.erase(it); break;
    case NIM_SETVERSION: if (it == g_icons.end()) return false; (*it)->version = U(N + 800); break;
    default: return true;
    }
    QueueChanged(); return true;
}
LRESULT CALLBACK TrayProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == g_wmShellHook && m) {
        if ((UINT)w == 0x8006 /*HSHELL_FLASH*/) SetFlashing((HWND)l, true); else if ((UINT)w == 6 /*HSHELL_REDRAW*/) SetFlashing((HWND)l, false);
        return 0;
    }
    if (m == WM_SIZE && w == SIZE_MINIMIZED) { ShowWindowAsync(h, SW_SHOWNOACTIVATE); return 0; }   // minimised with everything else: apps place their pop-ups by this window
    if (m == WM_COMMAND && LOWORD(w) == 407) { ToggleDesktop(); return 0; }   // other apps' "show desktop" (Shell.Application.ToggleDesktop) reaches us, not Explorer
    if (m == WM_DEVICECHANGE && (w == 0x8000 || w == 0x8004)) {   // a drive or a card arrived or left; its letter takes a moment
        auto* v = (DEV_BROADCAST_VOLUME*)l; if (w == DBT_DEVICEREMOVECOMPLETE && v && v->dbcv_devicetype == DBT_DEVTYP_VOLUME) Usb().Gone(v->dbcv_unitmask);
        if (w == DBT_DEVICEARRIVAL && v && v->dbcv_devicetype == DBT_DEVTYP_VOLUME) Usb().Arrived(v->dbcv_unitmask);
        UiOnce(800, [] { EjectSync(); }); return TRUE;
    }
    if (m == WM_COPYDATA) {
        auto* cds = (COPYDATASTRUCT*)l;
        if (cds->dwData == 1) return HandleNotify((const BYTE*)cds->lpData, cds->cbData);
        if (cds->dwData == 0) {   // appbar messages (docking apps, our own bars): Windows' own tray does the work; give up after 400 ms if it is busy
            HWND ex = MainTray(); DWORD_PTR res = 0; if (!ex) return 0;
            return SendMessageTimeoutW(ex, WM_COPYDATA, w, l, SMTO_ABORTIFHUNG, 400, &res) ? (LRESULT)res : 0;
        }
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}
HWND MakeChild(const wchar_t* cls, HWND parent, const wchar_t* text) {
    WNDCLASSEXW wc{sizeof wc}; wc.lpfnWndProc = DefWindowProcW; wc.hInstance = g_inst; wc.lpszClassName = cls; RegisterClassExW(&wc);
    return CreateWindowExW(0, cls, text, WS_CHILD, 0, 0, 1, 1, parent, nullptr, g_inst, nullptr);
}
void Mouse(TrayIcon& ic, bool left, bool down, bool dbl = false) {
    if (!ic.callback || !IsWindow(ic.hwnd)) return;
    POINT pt; GetCursorPos(&pt); DWORD pid = 0; GetWindowThreadProcessId(ic.hwnd, &pid); AllowSetForegroundWindow(pid);
    UINT msg = left ? (dbl ? WM_LBUTTONDBLCLK : down ? WM_LBUTTONDOWN : WM_LBUTTONUP) : (down ? WM_RBUTTONDOWN : WM_RBUTTONUP);
    auto post = [&](UINT m) {
        if (ic.version >= 4) PostMessageW(ic.hwnd, ic.callback, (WPARAM)(((pt.y & 0xFFFF) << 16) | (pt.x & 0xFFFF)), (LPARAM)((ic.id << 16) | (m & 0xFFFF)));
        else PostMessageW(ic.hwnd, ic.callback, ic.id, m);
    };
    post(msg); if (!down && ic.version >= 4) post(left ? NIN_SELECT : WM_CONTEXTMENU);
}
void ImportPromoted() {
    if (S.trayImported) return;
    HKEY root; if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Control Panel\\NotifyIconSettings", 0, KEY_READ, &root) == 0) {
        wchar_t name[128]; for (DWORD i = 0;; i++) {
            DWORD nl = 128; if (RegEnumKeyExW(root, i, name, &nl, nullptr, nullptr, nullptr, nullptr)) break;
            HKEY k; if (RegOpenKeyExW(root, name, 0, KEY_READ, &k)) continue;
            DWORD pr = 0, sz = 4; wchar_t path[1024]; DWORD ps = sizeof path;
            if (RegGetValueW(k, nullptr, L"IsPromoted", RRF_RT_DWORD, nullptr, &pr, &sz) == 0 && pr == 1 && RegGetValueW(k, nullptr, L"ExecutablePath", RRF_RT_REG_SZ, nullptr, path, &ps) == 0) {
                ws p = path;   // known-folder GUIDs at the start of the path
                static const std::pair<const wchar_t*, const KNOWNFOLDERID*> map[] = {{L"{6D809377-6AF0-444B-8957-A3773F02200E}", &FOLDERID_ProgramFilesX64}, {L"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", &FOLDERID_ProgramFilesX86},
                    {L"{F38BF404-1D43-42F2-9305-67DE0B28FC23}", &FOLDERID_Windows}, {L"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", &FOLDERID_System}, {L"{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", &FOLDERID_LocalAppData}, {L"{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", &FOLDERID_RoamingAppData}};
                for (auto& m : map) if (StartsI(p, m.first)) { p = KnownFolder(*m.second) + p.substr(wcslen(m.first)); break; }
                S.promotedTrayIcons.push_back(p);
            }
            RegCloseKey(k);
        }
        RegCloseKey(root);
    }
    S.trayImported = true; SaveSettingsSoon();
}

// ---------------- overflow flyout ----------------
struct OverflowWnd : Wnd {
    UINT_PTR poll = 0; bool downPrev = false; HWND fg0 = nullptr; RECT anchor{};
    OverflowWnd() { noActivate = true; }
};
Bar* g_ovBar = nullptr; std::vector<ws> g_ovKeys; std::vector<bool> g_ovHasImg;   // the open popup: whose it is and which icons it shows, in order
std::unique_ptr<OverflowWnd> g_ov; uint64_t g_ovGrace = 0;   // after a right-click the app takes the foreground a moment before its menu appears (and some menus aren't "#32768" at all): no dismissing until the next click or 15 s
void OverflowClose();
void EjectNote(wchar_t glyph, const ws& text, RECT at, float scale, unsigned ms, const ws& more = {}) {   // stays up: the pointer has usually moved on by the time the eject answers
    std::vector<MenuItem> lines{{text, glyph}}; if (!more.empty()) lines.push_back({more, 0});
    MenuShow(lines, at, true, scale, ms);
}
// The eject menu that is up, so it can be shown again in place when a card turns out to be gone. Its lines hold the token: replaced lines, no token.
std::weak_ptr<int> g_ejectShown; ws g_ejectLetters; RECT g_ejectAt{}; float g_ejectScale = 1;
ws EjectLetters() { ws all; for (auto& d : Usb().Get()) all += d.letters + L";"; return all; }
void EjectList(RECT at, float sc) {
    std::vector<MenuItem> items; auto shown = std::make_shared<int>(); g_ejectShown = shown; g_ejectLetters = EjectLetters(); g_ejectAt = at; g_ejectScale = sc;
    for (auto& d : Usb().Get()) {
        if (!items.empty()) items.push_back({L"", 0, nullptr, true});
        items.push_back({d.name + L" (" + d.letters + L")", 0xE88E, nullptr, false, true});
        if (!d.model.empty()) items.push_back({d.model, 0, nullptr, false, true});
        if (d.total) items.push_back({Fmt(L"%.0f GB free of %.0f GB", d.free / 1073741824.0, d.total / 1073741824.0), 0, nullptr, false, true});
        items.push_back({L"Eject", 0xF847, [d, at, sc, shown] {
            ws drive = d.name + L" (" + d.letters + L")";
            EjectNote(0xE88E, L"Ejecting " + drive + L"\u2026", at, sc, 30000);
            std::thread([d, drive, at, sc] {
                ws who; bool ok;
                if (d.slot) {   // a card: the reader stays on for the next one. The bar's own watch on it lets go first
                    ws letters; DWORD mask = 0; for (wchar_t c : d.letters) if (iswalpha(c)) { letters += c; mask |= 1u << (towupper(c) - L'A'); }
                    FreshWatch(mask, false); ok = CardEject(letters);
                    if (ok) Usb().Ejected(mask); else FreshWatch(mask, true);
                } else ok = UsbEject(d.device, who);
                UiOnce(0, [drive, at, sc, ok, who] {
                if (ok) EjectNote(0xE73E, L"Safe to remove " + drive, at, sc, 6000);
                else EjectNote(0xE7BA, L"Couldn't eject " + drive, at, sc, 8000, who.empty() ? ws(L"It's still busy. Try again.") : L"In use by " + who);
            }); }).detach();
        }});
    }
    if (items.empty()) MenuClose(); else MenuShow(items, at, true, sc);
}
void EjectMenu() {
    if (!g_ov || !g_ov->hwnd) return; RECT at = g_ov->anchor; float sc = g_ov->scale;
    OverflowClose(); EjectList(at, sc); Usb().Refresh();   // shown as known now, looked at again meanwhile: the menu never waits
}
// The icon is there exactly while a USB drive is.
void EjectShow() {
    if (!g_ejectShown.expired() && MenuOpen() && EjectLetters() != g_ejectLetters) EjectList(g_ejectAt, g_ejectScale);
    bool want = !Usb().Get().empty(); auto it = std::find_if(g_icons.begin(), g_icons.end(), [](auto& i) { return i->eject; });
    if (want == (it != g_icons.end())) return;
    if (want) { auto ic = std::make_shared<TrayIcon>(); ic->eject = true; ic->hwnd = g_wnd; ic->tip = L"Safely remove a USB drive"; g_icons.push_back(ic); } else g_icons.erase(it);
    Log(L"eject icon %s", want ? L"shown" : L"gone"); QueueChanged();
}
void EjectSync() {
    static bool wired = (Usb().changed = [] { UiPost([] { EjectShow(); }); }, true); (void)wired;   // once, before any worker exists
    Usb().Refresh();
}
void OverflowClose() { if (!g_ov || !g_ov->hwnd) return; if (g_ov->poll) { UiKillTimer(g_ov->poll); g_ov->poll = 0; } g_ov->CancelInput(); TipHide(); ShowWindow(g_ov->hwnd, SW_HIDE); }
View* TrayCell(View* parent, const std::shared_ptr<TrayIcon>& ic, float w) {
    auto* c = MkBox(parent); c->fw = w; c->fh = 40; c->radius = 4; c->hit = true; c->bgHover = SolidB(K::White, 0x22); if (!EqI(FileNameOf(ic->exe), L"DeskMode.exe")) c->tip = ic->tip; c->va = Al::Center; c->ha = Al::Start;   // DeskMode's status line is too long to be useful as a tooltip
    auto* p = c->Add(new Pic()); p->fw = p->fh = 16; p->ha = p->va = Al::Center; p->img = ic->img;
    if (!ic->img) { auto* g = MkGlyph(c, ic->eject ? 0xE88E : 0xE713, 14); g->ha = g->va = Al::Center; }
    // The cell is bound to the icon's key, not the object: an app can remove and re-add an icon before the refresh, and the cell is then kept (updated in place).
    auto find = [key = ic->Key()] { for (auto& i : g_icons) if (i->Key() == key) return i; return std::shared_ptr<TrayIcon>(); }; auto last = std::make_shared<uint64_t>(0);
    c->onClick = [find, last] {
        auto i = find(); if (!i) return; uint64_t t = Now(); bool dbl = *last && t - *last < GetDoubleClickTime(); *last = dbl ? 0 : t;
        Mouse(*i, true, true); Mouse(*i, true, false); if (dbl) { Mouse(*i, true, true, true); Mouse(*i, true, false); } OverflowClose();
    };
    auto rc = [find] { auto i = find(); if (!i) return; g_ovGrace = Now() + 15000; Mouse(*i, false, true); Mouse(*i, false, false); };   // the popup stays: it is the app's menu you are after, and the popup closes itself once that menu is gone
    c->onRight = rc; c->onLong = rc;
    if (ic->eject) c->onClick = c->onRight = c->onLong = [] { EjectMenu(); };
    return c;
}
}

// An icon removed and added again before the refresh keeps its key and its cell: a click on that cell must reach the new icon.
bool TrayClickSelfTest(ws& detail) {
    HWND h = CreateWindowExW(0, L"STATIC", L"", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, g_inst, nullptr);
    auto add = [&] { auto ic = std::make_shared<TrayIcon>(); ic->hwnd = h; ic->id = 7; ic->callback = WM_APP + 1; g_icons.push_back(ic); return ic; };
    View box; View* c = TrayCell(&box, add(), 32);
    g_icons.pop_back(); add();   // NIM_DELETE + NIM_ADD within the 60 ms before the refresh
    c->onClick(); MSG m; int n = 0; while (PeekMessageW(&m, h, WM_APP + 1, WM_APP + 1, PM_REMOVE)) n++;
    g_icons.pop_back(); DestroyWindow(h); detail = Fmt(L"%d messages", n); return n > 0;
}

void TrayStart() {
    g_wmTaskbarCreated = RegisterWindowMessageW(L"TaskbarCreated"); g_wmShellHook = RegisterWindowMessageW(L"SHELLHOOK"); ImportPromoted();
    WNDCLASSEXW wc{sizeof wc}; wc.lpfnWndProc = TrayProc; wc.hInstance = g_inst; wc.lpszClassName = L"Shell_TrayWnd"; RegisterClassExW(&wc);
    g_wnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT, L"Shell_TrayWnd", L"", WS_POPUP, 0, 0, 1, 1, nullptr, nullptr, g_inst, nullptr);
    if (!g_wnd) { Log(L"Tray: cannot create Shell_TrayWnd"); return; }
    SetLayeredWindowAttributes(g_wnd, 0, 0, LWA_ALPHA);
    HWND notify = MakeChild(L"TrayNotifyWnd", g_wnd, L""), pager = MakeChild(L"SysPager", notify, L""); MakeChild(L"ToolbarWindow32", pager, L"Notification Area");   // children some apps look for
    ShowWindow(g_wnd, SW_SHOWNOACTIVATE); RegisterShellHookWindow(g_wnd); TrayKeepOnTop();
    TaskProgressAttach(g_wnd);   // before the broadcast: apps ask where to report progress when they set their taskbar link up
    SendNotifyMessageW(HWND_BROADCAST, g_wmTaskbarCreated, 0, 0);    // ask every running app to register its icon with us
    UiTimer(3000, [] { if (std::erase_if(g_icons, [](auto& i) { return !IsWindow(i->hwnd); })) TrayRefresh(); TrayKeepOnTop(); });   // rebuilding every 3 s flickered the tray and closed the overflow popup
    Log(L"Tray: taking over Shell_TrayWnd");
    UiOnce(1500, [] { EjectSync(); });
}
void TrayStop() {
    if (!g_wnd) return; TaskProgressAttach(nullptr); DestroyWindow(g_wnd); g_wnd = nullptr;
    SendNotifyMessageW(HWND_BROADCAST, g_wmTaskbarCreated, 0, 0);    // Windows' own tray is the first Shell_TrayWnd again: apps re-register
}
void TrayKeepOnTop() { if (g_wnd && FindWindowW(L"Shell_TrayWnd", nullptr) != g_wnd) SetWindowPos(g_wnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
// After Explorer restarts its new taskbar window sits above ours, and apps put their icons back there ("TaskbarCreated"): ours goes on top again and asks once more.
void TrayAnnounce() { if (!g_wnd) return; SetWindowPos(g_wnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); SendNotifyMessageW(HWND_BROADCAST, g_wmTaskbarCreated, 0, 0); }
// Only when it really moved: a SetWindowPos that changes nothing still makes Windows send the pointer a fake mouse move, which un-hid it every second while typing (proven 2026-12-12).
void TrayPlace(const RECT& r) { if (!g_wnd) return; RECT c; if (GetWindowRect(g_wnd, &c) && EqualRect(&c, &r) && (GetWindowLongPtrW(g_wnd, GWL_EXSTYLE) & WS_EX_TOPMOST)) return; SetWindowPos(g_wnd, HWND_TOPMOST, r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOACTIVATE); }
bool OverflowFill(bool show);
void TrayRefresh() {
    // An icon that only changes its picture or tip (Task Manager's CPU, a sync tool) must not rebuild the bar's cells: a press on a cell that is deleted under the pointer
    // never completes (the click is lost), and the same icons rebuilt many times a second is wasted work. Same icons: update in place. Different: rebuild, but not under a press.
    static std::map<Bar*, std::pair<std::vector<ws>, std::vector<bool>>> barKeys;
    for (auto* bar : AllBars()) {
        std::vector<std::shared_ptr<TrayIcon>> mine; bool any = false;
        for (auto& ic : g_icons) { if (ic->hidden) continue; if (IsPromoted(*ic)) mine.push_back(ic); else any = true; }
        std::vector<ws> keys; std::vector<bool> has; for (auto& ic : mine) { keys.push_back(ic->Key()); has.push_back((bool)ic->img); }
        bar->overflowBtn->onClick = [bar] { TrayToggleOverflow(bar); };   // Set on every pass, not only after a rebuild: with no pinned icons no rebuild happens and the arrow did nothing
        auto& prev = barKeys[bar];
        if (prev.first == keys && prev.second == has && bar->trayBox->kids.size() == mine.size()) {
            bool ok = true; for (size_t i = 0; i < mine.size(); i++) if (bar->trayBox->kids[i]->kids.empty()) ok = false;
            if (ok) {
                for (size_t i = 0; i < mine.size(); i++) { View* c = bar->trayBox->kids[i]; if (mine[i]->img) static_cast<Pic*>(c->kids[0])->img = mine[i]->img; if (!EqI(FileNameOf(mine[i]->exe), L"DeskMode.exe")) c->tip = mine[i]->tip; }
                bar->overflowBtn->Show(any); bar->Invalidate(); continue;
            }
        }
        if ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) { static bool again = false; if (!again) { again = true; UiOnce(300, [] { again = false; TrayRefresh(); }); } continue; }   // not under a press: the cell being pressed would be deleted
        bar->trayBox->Clear(); for (auto& ic : mine) TrayCell(bar->trayBox, ic, 32);
        bar->overflowBtn->Show(any); bar->Relayout(); prev = {keys, has};
    }
    // The overflow popup, if it is open, follows too (it used to keep the icons it opened with: one that had gone stayed clickable, a new one did not appear).
    if (!g_ov || !g_ov->hwnd || !IsWindowVisible(g_ov->hwnd)) return;
    auto bars = AllBars(); if (std::find(bars.begin(), bars.end(), g_ovBar) == bars.end()) { OverflowClose(); return; }   // its bar is gone (a screen unplugged)
    std::vector<std::shared_ptr<TrayIcon>> list; for (auto& ic : g_icons) if (!ic->hidden && !IsPromoted(*ic)) list.push_back(ic);
    std::vector<ws> keys; std::vector<bool> has; for (auto& ic : list) { keys.push_back(ic->Key()); has.push_back((bool)ic->img); }
    View* grid = g_ov->root->kids.empty() ? nullptr : g_ov->root->kids[0];
    if (keys == g_ovKeys && has == g_ovHasImg && grid && grid->kids.size() == list.size()) {   // the same icons, perhaps redrawn (a network icon blinking): new pictures and tips in place, nothing under the pointer is rebuilt
        for (size_t i = 0; i < list.size(); i++) { View* c = grid->kids[i]; if (list[i]->img && !c->kids.empty()) static_cast<Pic*>(c->kids[0])->img = list[i]->img; if (!EqI(FileNameOf(list[i]->exe), L"DeskMode.exe")) c->tip = list[i]->tip; }
        g_ov->Invalidate(); return;
    }
    if ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) { static bool again = false; if (!again) { again = true; UiOnce(300, [] { again = false; TrayRefresh(); }); } return; }   // not under a press: the cell being pressed would be deleted
    g_ov->CancelInput(); TipHide(); if (!OverflowFill(false)) OverflowClose();
}
void TrayToggleOverflow(Bar* bar) {
    if (g_ov && g_ov->hwnd && IsWindowVisible(g_ov->hwnd)) { OverflowClose(); return; }
    { bool any = false; for (auto& ic : g_icons) if (!ic->hidden && !IsPromoted(*ic)) any = true; if (!any) return; }
    RECT a0 = bar->ScreenRect(bar->overflowBtn); POINT mid0{(a0.left + a0.right) / 2, (a0.top + a0.bottom) / 2};
    if (!g_ov) { g_ov = std::make_unique<OverflowWnd>(); g_ov->Create(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE, WS_POPUP, mid0.x, mid0.y, 10, 10); StyleFlyout(g_ov->hwnd, true); }
    g_ovBar = bar; if (!OverflowFill(true)) return;
    OverflowWnd& o = *g_ov; o.fg0 = GetForegroundWindow(); if (o.poll) { UiKillTimer(o.poll); o.poll = 0; }
    o.downPrev = (GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000;
    o.poll = UiTimer(40, [] {
        if (!g_ov) return; OverflowWnd& w = *g_ov; POINT p; GetCursorPos(&p); RECT r2; GetWindowRect(w.hwnd, &r2); RECT ar = w.anchor;
        bool down = (GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000;
        HWND appMenu = FindWindowW(L"#32768", nullptr); if (appMenu && IsWindowVisible(appMenu)) { w.downPrev = down; return; }   // an icon's own context menu is open: leave everything alone until it is gone
        bool grace = Now() < g_ovGrace;
        if (down && !w.downPrev && !PtInRect(&r2, p) && !PtInRect(&ar, p) && !MenuContains(p)) { if (grace) { g_ovGrace = 0; w.downPrev = down; return; } OverflowClose(); return; }   // grace: that click is on the app's menu
        w.downPrev = down; if (!grace && GetForegroundWindow() != w.fg0 && ClassOf(GetForegroundWindow()) != kWndClass) OverflowClose();   // switching app closes it
    });
}
// Fills the popup with the icons that are not on the bar and sizes it to them, above its bar's arrow. show: it is being opened (place and show it); otherwise it is
// already open and only its content and size change. False = there is nothing to show.
bool OverflowFill(bool show) {
    Bar* bar = g_ovBar; if (!bar || !g_ov || !g_ov->hwnd) return false;
    std::vector<std::shared_ptr<TrayIcon>> list; for (auto& ic : g_icons) if (!ic->hidden && !IsPromoted(*ic)) list.push_back(ic);
    if (list.empty()) return false;
    g_ovKeys.clear(); g_ovHasImg.clear(); for (auto& ic : list) { g_ovKeys.push_back(ic->Key()); g_ovHasImg.push_back((bool)ic->img); }
    RECT a = bar->ScreenRect(bar->overflowBtn); POINT mid{(a.left + a.right) / 2, (a.top + a.bottom) / 2};
    OverflowWnd& o = *g_ov; if (show) { SetWindowPos(o.hwnd, nullptr, mid.x, mid.y, 10, 10, SWP_NOACTIVATE | SWP_NOZORDER); o.UpdateScale(); } float sc = o.scale;
    View* r = o.root; r->Clear(); r->lay = Lay::V; r->bg = PanelBrush(); r->borderW = 1; r->border = Col(K::White, K::CardLine); r->radius = 10; r->pad = Thick(8);
    auto* grid = MkBox(r, Lay::Uniform); grid->cols = std::min<int>(4, (int)list.size()); grid->gap = 2; grid->cellH = 40;
    for (auto& ic : list) TrayCell(grid, ic, 40)->ha = Al::Center;
    float w = grid->cols * 40.f + (grid->cols - 1) * 2 + 16; Sz d = r->Measure({w, INF}); int pw = (int)ceilf(d.w * sc), ph = (int)ceilf(d.h * sc);
    HMONITOR mon = MonitorFromPoint(mid, MONITOR_DEFAULTTONEAREST); MONITORINFO mi{sizeof mi}; GetMonitorInfoW(mon, &mi);
    int x = std::clamp((int)a.right - pw, (int)mi.rcMonitor.left + 4, (int)mi.rcMonitor.right - pw - 4), y = g_dev ? a.bottom + (int)(8 * sc) : a.top - ph - (int)(8 * sc);
    SetWindowPos(o.hwnd, HWND_TOPMOST, x, y, pw, ph, SWP_NOACTIVATE | (show ? SWP_SHOWWINDOW : 0)); o.Relayout(); o.anchor = a; return true;
}
