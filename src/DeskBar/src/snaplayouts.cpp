#include "pch.h"
#include "flyout.h"
#include "gameevening.h"

// Snap layouts (Settings > Screens, off by default): DeskBar's own layout picker when a window is dragged to the top of a screen, or on Windows key + Z.
// Off: nothing here runs. A chosen window is moved once, never chased.
void MoveWindowVisible(HWND h, const RECT& visible);   // winmove.cpp: one move that lands the visible frame on the rect
namespace {
const wchar_t* kExplorerAdvanced = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced";
const wchar_t* kSnapBar = L"EnableSnapBar";          // Windows' own drag-to-top snap layouts (missing = on)
const wchar_t* kSnapBarPrev = L"DeskBarPrevSnapBar"; // what was there before DeskBar turned it off; 0xFFFFFFFF = nothing

bool ReadDword(HKEY k, const wchar_t* name, DWORD& v) { DWORD t = 0, n = sizeof v; return RegQueryValueExW(k, name, nullptr, &t, (BYTE*)&v, &n) == 0 && t == REG_DWORD; }
void WriteDword(HKEY k, const wchar_t* name, DWORD v) { RegSetValueExW(k, name, 0, REG_DWORD, (const BYTE*)&v, sizeof v); }

RECT Visible(HWND h) { RECT r{}; if (FAILED(DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof r))) GetWindowRect(h, &r); return r; }
bool Arranged(HWND h) { typedef BOOL(WINAPI * Fn)(HWND); static Fn f = (Fn)GetProcAddress(GetModuleHandleW(L"user32.dll"), "IsWindowArranged"); return f && f(h); }
ws R(const RECT& r) { return Fmt(L"%d,%d,%d,%d", (int)r.left, (int)r.top, (int)r.right, (int)r.bottom); }

DWORD Integrity(HANDLE process) {   // MAXDWORD = Windows would not say, which is how a higher-rights program looks from here
    HANDLE t = nullptr; if (!OpenProcessToken(process, TOKEN_QUERY, &t)) return MAXDWORD;
    BYTE buf[128]; DWORD n = 0, level = MAXDWORD;
    if (GetTokenInformation(t, TokenIntegrityLevel, buf, sizeof buf, &n)) { PSID sid = ((TOKEN_MANDATORY_LABEL*)buf)->Label.Sid; level = *GetSidSubAuthority(sid, *GetSidSubAuthorityCount(sid) - 1); }
    CloseHandle(t); return level;
}
SnapWin Look(HWND h) {
    SnapWin w; DWORD pid = 0; GetWindowThreadProcessId(h, &pid); int cloak = 0; DwmGetWindowAttribute(h, DWMWA_CLOAKED, &cloak, sizeof cloak);
    w.visible = IsWindowVisible(h) && !cloak; w.minimised = IsIconic(h); w.own = pid == GetCurrentProcessId(); w.hung = IsHungAppWindow(h);
    w.style = (DWORD)GetWindowLongPtrW(h, GWL_STYLE); w.ex = (DWORD)GetWindowLongPtrW(h, GWL_EXSTYLE); w.cls = ClassOf(h);
    HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid); w.elevated = !p || Integrity(p) > Integrity(GetCurrentProcess()); if (p) CloseHandle(p);
    return w;
}

// The one move. A maximized window is restored straight into the zone (one placement, no restore-then-move).
void Place(HWND h, const RECT& to) {
    RECT was = Visible(h);
    if (IsZoomed(h)) {
        WINDOWPLACEMENT wp{sizeof wp}; RECT o; GetWindowRect(h, &o); MONITORINFO mi{sizeof mi};
        if (!GetWindowPlacement(h, &wp) || !GetMonitorInfoW(MonitorFromRect(&to, MONITOR_DEFAULTTONEAREST), &mi)) return;
        UINT line = 0;   // Windows 10 cannot be asked (the number is Windows 11's): its visible line is 1 px
        if (FAILED(DwmGetWindowAttribute(h, 37 /*DWMWA_VISIBLE_FRAME_BORDER_THICKNESS*/, &line, sizeof line))) line = 1;
        int side = std::max(0L, was.left - o.left - (LONG)line);   // the invisible border once restored (maximized it is wider by the visible line: 8 vs 7 px); none on top
        RECT n{to.left - side, to.top, to.right + side, to.bottom + side};
        OffsetRect(&n, mi.rcMonitor.left - mi.rcWork.left, mi.rcMonitor.top - mi.rcWork.top);   // placements are in work-area coordinates
        wp.rcNormalPosition = n; wp.showCmd = SW_SHOWNOACTIVATE; wp.flags = WPF_ASYNCWINDOWPLACEMENT; SetWindowPlacement(h, &wp);
    } else MoveWindowVisible(h, to);
}

// Explorer reads EnableSnapBar once and keeps its own copy: writing the value, or any settings notice, leaves its snap bar as it was. This is the call Windows' Settings makes to have it read again.
// Undocumented (twinui.dll): should a Windows update change it, the log says so and Explorer takes the value at the next sign-in.
struct __declspec(uuid("4214f6fa-eb36-4e2f-9ca2-23fdc1832df7")) IExplorerSettings : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Reread(int id) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetBool(int id, BOOL* on) = 0;
};
// What Explorer is using for its snap bar, after reading the setting again if asked: 1 on, 0 off, -1 no Explorer shell answering, -2 it no longer offers this.
int ExplorerSnapBar(bool reread) {
    static const GUID kShell{0xc2f03a33, 0x21f5, 0x47fa, {0xb4, 0xbb, 0x15, 0x63, 0x62, 0xa2, 0xf2, 0x39}}, kSettings{0x53660488, 0x8855, 0x460b, {0xa9, 0xab, 0x5c, 0xfc, 0x6b, 0x50, 0x12, 0xca}};
    const int kSnapBarId = 12;
    ComPtr<IServiceProvider> shell; if (FAILED(CoCreateInstance(kShell, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&shell)))) return -1;
    ComPtr<IExplorerSettings> cache; if (FAILED(shell->QueryService(kSettings, IID_PPV_ARGS(&cache)))) return -2;
    BOOL on = FALSE; if ((reread && FAILED(cache->Reread(kSnapBarId))) || FAILED(cache->GetBool(kSnapBarId, &on))) return -2;
    return on ? 1 : 0;
}
// Off the UI thread: it is another program answering. waitMs: for a quit, which must not end before Explorer was told.
void TellExplorer(DWORD waitMs) {
    std::thread t([] {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        int on = -1; for (int i = 0; i < 60 && (on = ExplorerSnapBar(true)) < 0; i++) Sleep(1000);   // at sign-in Explorer, or this part of it, may not be up yet
        Log(L"snap layouts: Explorer's snap bar is now %s", on == 1 ? L"on" : on == 0 ? L"off" : on == -1 ? L"unknown (Explorer did not answer)" : L"unknown (this Windows has no way to tell it)");
        CoUninitialize();
    });
    WaitForSingleObject(t.native_handle(), waitMs); t.detach();
}

struct Preview : View {   // a small picture of a screen; its children are the zones
    std::vector<Zf> z;
    void ArrangeContent(Rf in) override {
        for (size_t i = 0; i < kids.size() && i < z.size(); i++) kids[i]->Arrange(Rf::XYWH(in.l + z[i].x * in.w(), in.t + z[i].y * in.h(), z[i].w * in.w(), z[i].h * in.h()).Inset(1.5f));
    }
};

struct Cell { View* v; Label* num; int layout, zone; Zf f; };
struct Picker : Wnd {
    std::vector<Cell> cells; std::vector<Label*> layoutNums; int sel = -1, picked = -1, layouts = 0; bool keys = false; HWND target = nullptr; RECT work{}; bool quiet = false;   // quiet: the self-test never takes the focus

    void Build(float wDip, float hDip) {
        auto sets = SnapSets(wDip, hDip); bool tall = hDip > wDip; cells.clear(); layoutNums.clear(); sel = picked = -1; layouts = (int)sets.size();
        auto* r = new View(); r->lay = Lay::H; r->gap = 10; r->pad = Thick(12); r->bg = PanelBrush(true);
        for (int i = 0; i < (int)sets.size(); i++) {
            auto* col = MkBox(r, Lay::V); col->gap = 4;
            auto* box = col->Add(new Preview()); box->z = sets[i]; box->fw = tall ? 60.f : 104.f; box->fh = tall ? 92.f : 68.f;
            for (int k = 0; k < (int)sets[i].size(); k++) {
                int n = (int)cells.size(); auto* c = box->Add(new View()); c->radius = 4; c->hit = true; c->bg = SolidB(K::White, 0x38);
                c->accName = Fmt(L"Layout %d, zone %d", i + 1, k + 1); c->onClick = [this, n] { Choose(n); }; c->onHover = [this, n](bool on) { if (on && keys) Select(n); };
                auto* num = MkLabel(c, Fmt(L"%d", k + 1), FText(12, 600)); num->ha = num->va = Al::Center; num->visible = false;
                cells.push_back({c, num, i, k, sets[i][k]});
            }
            if (keys) { auto* l = MkLabel(col, Fmt(L"%d", i + 1), FText(12, 600)); l->ha = Al::Center; layoutNums.push_back(l); }
        }
        SetRoot(r);
    }
    void Show(const Mon& m) {   // drawn completely while cloaked, then uncloaked: never a blank or half-painted frame
        
        if (!hwnd) {
            rt.Reset(); gfx.Reset(nullptr);   // closed by Alt+F4: the old drawing surface belongs to the destroyed window
            transparent = ThemeIsGlass(CurrentTheme()); Create(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, WS_POPUP, -30000, -30000, 100, 100);
            StyleFlyout(hwnd, true); if (transparent) ApplyGlass(hwnd);
            onKeyDown = [this](UINT vk, bool, bool) { return Key(vk); };
            onDeactivate = [this] { if (keys && Visible()) Hide(); };
        }
        BOOL cloak = TRUE; DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, &cloak, sizeof cloak);
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, (GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & ~WS_EX_NOACTIVATE) | (keys && !quiet ? 0 : WS_EX_NOACTIVATE));
        work = m.work; SetWindowPos(hwnd, nullptr, work.left + 20, work.top + 20, 100, 100, SWP_NOACTIVATE | SWP_NOZORDER); UpdateScale();   // on the target screen first, for its scaling
        float ww = (work.right - work.left) / scale, wh = (work.bottom - work.top) / scale; Build(ww, wh);
        Sz d = root->Measure({INF, INF}); int w = (int)ceilf(d.w * scale), h = (int)ceilf(d.h * scale);
        SetWindowPos(hwnd, HWND_TOPMOST, work.left + (work.right - work.left - w) / 2, work.top + (int)(12 * scale), w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        needLayout = true; PaintNow(); DwmFlush(); cloak = FALSE; DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, &cloak, sizeof cloak);
    }
    void Hide() { if (hwnd) ShowWindow(hwnd, SW_HIDE); }
    void Select(int n) {
        if (n == sel) return; sel = n;
        for (int i = 0; i < (int)cells.size(); i++) cells[i].v->bg = i == sel ? SolidB(K::Accent) : SolidB(K::White, 0x38);
        Invalidate();
    }
    void PickLayout(int i) {   // Windows key + Z, then a number: the layout; a second number: the zone
        picked = i; for (auto* l : layoutNums) l->opacity = i < 0 ? 1.f : 0.35f;
        for (auto& c : cells) c.num->Show(c.layout == i);
        for (int n = 0; n < (int)cells.size() && i >= 0; n++) if (cells[n].layout == i) { Select(n); break; }
        Invalidate();
    }
    bool Key(UINT vk) {
        if (vk == VK_ESCAPE) { if (picked >= 0) PickLayout(-1); else Back(); return true; }
        int d = vk >= '1' && vk <= '9' ? (int)vk - '1' : vk >= VK_NUMPAD1 && vk <= VK_NUMPAD9 ? (int)vk - VK_NUMPAD1 : -1;
        if (d >= 0) {
            if (picked < 0) { if (d < layouts) PickLayout(d); }
            else for (int n = 0; n < (int)cells.size(); n++) if (cells[n].layout == picked && cells[n].zone == d) { Choose(n); break; }
            return true;
        }
        if (vk == VK_LEFT || vk == VK_RIGHT || vk == VK_UP || vk == VK_DOWN) {
            if (needLayout) Layout();
            std::vector<RECT> r; for (auto& c : cells) r.push_back({(LONG)c.v->rc.l, (LONG)c.v->rc.t, (LONG)c.v->rc.r, (LONG)c.v->rc.b});
            Select(SnapNext(r, sel, vk)); return true;
        }
        if ((vk == VK_RETURN || vk == VK_SPACE) && sel >= 0) { Choose(sel); return true; }
        return false;
    }
    void Back() { Hide(); if (!quiet && IsWindow(target)) ForceForeground(target); }
    void Choose(int n) {
        if (!keys || n < 0 || n >= (int)cells.size()) return;
        if (!IsWindow(target)) { Hide(); return; }   // it closed while the picker was up
        Cell c = cells[n]; Log(L"snap layouts: zone %d of layout %d chosen (Windows key + Z)", c.zone + 1, c.layout + 1);
        Hide(); Place(target, SnapZoneRect(work, c.f)); if (!quiet) ForceForeground(target);
    }
};
Picker& P() { static Picker* p = new Picker(); return *p; }

// ---------- dragging ----------
struct Drag { HWND h = nullptr; RECT start{}; UINT dpi = 96; bool loose = false; UINT_PTR timer = 0; int atTop = 0, idle = 0; } g_drag;   // UI thread
struct Armed { HWND h = nullptr; RECT hit{}, to{}, start{}; int layout = 0, zone = 0; } g_armed;   // the zone under the pointer: written by the UI thread, read where the drop is seen
std::mutex g_armMu;
void Arm(const Armed& a) { std::lock_guard<std::mutex> l(g_armMu); g_armed = a; }
void StopDrag() { if (g_drag.timer) UiKillTimer(g_drag.timer); g_drag = {}; Arm({}); if (P().Visible() && !P().keys) P().Hide(); }
void DragAt(POINT pt, const Mon& m) {   // where the pointer is during a drag: show, highlight or put away the picker
    Picker& p = P(); bool top = pt.y <= m.bounds.top + (int)(16 * m.scale);
    bool shown = p.Visible() && !p.keys && EqualRect(&p.work, &m.work);
    if (!shown) {
        if (p.Visible()) p.Hide();
        g_drag.atTop = top ? g_drag.atTop + 1 : 0; Arm({});
        if (g_drag.atTop < 2) return;   // two looks in a row (60 ms): only passing the top edge shows nothing
        p.keys = false; p.Show(m);
    } else {
        RECT around; GetWindowRect(p.hwnd, &around); int slack = (int)(32 * p.scale); InflateRect(&around, slack, slack); around.top = m.bounds.top;
        if (!top && !PtInRect(&around, pt)) { p.Hide(); g_drag.atTop = 0; Arm({}); return; }
    }
    int at = -1; RECT hit{};
    for (int i = 0; i < (int)p.cells.size() && at < 0; i++) { RECT r = p.ScreenRect(p.cells[i].v); if (PtInRect(&r, pt)) { at = i; hit = r; } }
    p.Select(at);
    if (at < 0) Arm({}); else Arm({g_drag.h, hit, SnapZoneRect(m.work, p.cells[at].f), g_drag.start, p.cells[at].layout, p.cells[at].zone});
}
void Tick() {
    if (!g_drag.h) return;
    GUITHREADINFO gi{sizeof gi}; bool moving = IsWindow(g_drag.h) && GetGUIThreadInfo(GetWindowThreadProcessId(g_drag.h, nullptr), &gi) && (gi.flags & GUI_INMOVESIZE);
    if (!moving) { if (++g_drag.idle > 10) StopDrag(); return; }   // the drag ended without telling us (the window closed)
    g_drag.idle = 0;
    RECT r; GetWindowRect(g_drag.h, &r);
    if (!g_drag.loose && GetDpiForWindow(g_drag.h) == g_drag.dpi && (std::abs((r.right - r.left) - (g_drag.start.right - g_drag.start.left)) > 2 || std::abs((r.bottom - r.top) - (g_drag.start.bottom - g_drag.start.top)) > 2)) { StopDrag(); return; }   // a resize, not a move
    POINT pt; GetCursorPos(&pt); HMONITOR h = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
    for (auto& m : Monitors()) if (m.h == h) { DragAt(pt, m); return; }
}
void StartDrag(HWND h, RECT start, UINT dpi, bool loose) {   // where it was, read as the drag began
    StopDrag(); if (!S.snapLayouts) return;
    POINT pt; GetCursorPos(&pt); DWORD_PTR ht = 0; SendMessageTimeoutW(h, WM_NCHITTEST, 0, MAKELPARAM(pt.x, pt.y), SMTO_ABORTIFHUNG, 50, &ht);
    if ((ht >= HTLEFT && ht <= HTBOTTOMRIGHT) || ht == HTGROWBOX) return;   // resizing from an edge
    if (ws why = SnapSkipReason(Look(h)); !why.empty()) { Log(L"snap layouts: skipped: %s", why.c_str()); return; }
    if (GameFullscreenUp()) { Log(L"snap layouts: skipped, a full-screen game is up"); return; }
    if (P().Visible()) P().Hide();
    g_drag.h = h; g_drag.start = start; g_drag.dpi = dpi; g_drag.loose = loose;
    g_drag.timer = UiTimer(30, Tick);
}
// Drop on a zone? Then the one move happens here. Any thread.
bool TakeDrop(HWND h, POINT pt, bool escHeld) {
    Armed a; { std::lock_guard<std::mutex> l(g_armMu); a = g_armed; g_armed = {}; }
    if (a.h != h || !h || !PtInRect(&a.hit, pt)) return false;
    RECT now; GetWindowRect(h, &now);
    if (escHeld || EqualRect(&now, &a.start)) { Log(L"snap layouts: the drag was cancelled, nothing moved"); return false; }   // Esc puts the window back where it started
    Log(L"snap layouts: zone %d of layout %d chosen (drag)", a.zone + 1, a.layout + 1);
    Place(h, a.to); return true;
}
}

// ---------- layout maths (no window calls: the self-test runs it on pretend screens) ----------
std::vector<std::vector<Zf>> SnapSets(float wDip, float hDip) {
    const float t = 1.f / 3; bool tall = hDip > wDip; float across = tall ? wDip : wDip / 3;
    std::vector<std::vector<Zf>> v{{{0, 0, .5f, 1}, {.5f, 0, .5f, 1}}, {{0, 0, 2 * t, 1}, {2 * t, 0, t, 1}}};
    if (tall) v = {{{0, 0, 1, .5f}, {0, .5f, 1, .5f}}, {{0, 0, 1, 2 * t}, {0, 2 * t, 1, t}}, {{0, 0, 1, t}, {0, t, 1, t}, {0, 2 * t, 1, t}}};
    else if (across >= 360) v.push_back({{0, 0, t, 1}, {t, 0, t, 1}, {2 * t, 0, t, 1}});   // a third of a narrow screen is too narrow to use
    if (!tall || across >= 700) v.push_back({{0, 0, .5f, .5f}, {.5f, 0, .5f, .5f}, {0, .5f, .5f, .5f}, {.5f, .5f, .5f, .5f}});
    if (tall) v.push_back({{0, 0, 1, .5f}, {0, .5f, .5f, .5f}, {.5f, .5f, .5f, .5f}}); else v.push_back({{0, 0, .5f, 1}, {.5f, 0, .5f, .5f}, {.5f, .5f, .5f, .5f}});
    return v;
}
RECT SnapZoneRect(const RECT& w, const Zf& z) {   // each edge rounded on its own, so neighbouring zones meet exactly
    double W = w.right - w.left, H = w.bottom - w.top;
    return {w.left + (LONG)lround(z.x * W), w.top + (LONG)lround(z.y * H), w.left + (LONG)lround((z.x + z.w) * W), w.top + (LONG)lround((z.y + z.h) * H)};
}
int SnapNext(const std::vector<RECT>& r, int from, UINT vk) {   // the nearest zone in the arrow's direction; none that way: stay
    if (r.empty()) return -1; if (from < 0 || from >= (int)r.size()) return 0;
    auto cx = [&](int i) { return (r[i].left + r[i].right) / 2; }; auto cy = [&](int i) { return (r[i].top + r[i].bottom) / 2; };
    bool side = vk == VK_LEFT || vk == VK_RIGHT; int sign = vk == VK_RIGHT || vk == VK_DOWN ? 1 : -1, best = from; long bd = LONG_MAX;
    for (int i = 0; i < (int)r.size(); i++) {
        long along = sign * (side ? cx(i) - cx(from) : cy(i) - cy(from)), off = std::abs(side ? cy(i) - cy(from) : cx(i) - cx(from));
        if (along > 0 && along + off * 4 < bd) { bd = along + off * 4; best = i; }
    }
    return best;
}
ws SnapSkipReason(const SnapWin& w) {
    if (!w.visible) return L"not visible"; if (w.minimised) return L"minimised"; if (w.own) return L"DeskBar's own window"; if (w.hung) return L"not responding";
    if (w.style & WS_CHILD) return L"part of another window"; if (w.ex & WS_EX_TOOLWINDOW) return L"a tool window"; if (!(w.style & WS_THICKFRAME)) return L"cannot be resized";
    if (w.cls == L"Progman" || w.cls == L"WorkerW" || w.cls == L"Shell_TrayWnd" || w.cls == L"Shell_SecondaryTrayWnd" || w.cls == L"Ghost") return L"part of Windows";
    if (w.elevated) return L"runs as administrator";
    return L"";
}
// Windows' own drag-to-top layouts off while ours are on; what was there is kept beside it and put back. A value changed by hand meanwhile is left alone.
bool SnapBarSet(bool off, const wchar_t* key) {
    HKEY k; if (RegCreateKeyExW(HKEY_CURRENT_USER, key, 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &k, nullptr) != 0) { Log(L"snap layouts: could not open Windows' setting"); return false; }
    DWORD val = 0, prev = 0; bool has = ReadDword(k, kSnapBar, val), marked = ReadDword(k, kSnapBarPrev, prev);
    if (off) { if (!marked) WriteDword(k, kSnapBarPrev, has ? val : 0xFFFFFFFF); WriteDword(k, kSnapBar, 0); }
    else if (marked) {
        if (has && val == 0) { if (prev == 0xFFFFFFFF) RegDeleteValueW(k, kSnapBar); else WriteDword(k, kSnapBar, prev); }
        RegDeleteValueW(k, kSnapBarPrev);
    }
    RegCloseKey(k); return off || marked;
}
void SnapLayoutsApply() {
    if (g_dev) return;
    HKEY k; DWORD prev; bool marked = false; if (RegOpenKeyExW(HKEY_CURRENT_USER, kExplorerAdvanced, 0, KEY_READ, &k) == 0) { marked = ReadDword(k, kSnapBarPrev, prev); RegCloseKey(k); }
    if (!S.snapLayouts) { if (!marked) return; StopDrag(); P().Hide(); }   // never switched on: Windows' setting is not touched
    SnapBarSet(S.snapLayouts, kExplorerAdvanced);
    TellExplorer(0);
    Log(L"snap layouts: %s, Windows' own drag-to-top layouts %s", S.snapLayouts ? L"on" : L"off", S.snapLayouts ? L"switched off" : L"put back");
}
// Quit, sign-out, uninstall, DeskBar giving up: Windows gets its own layouts back. The next start turns them off again.
void SnapLayoutsRemove() {
    if (!SnapBarSet(false, kExplorerAdvanced)) return;
    TellExplorer(2000);
    Log(L"snap layouts: Windows' own drag-to-top layouts put back");
}
bool SnapKeyIsOurs(UINT vk, bool winDown, bool ctrl, bool alt, bool shift, bool on) { return on && vk == 'Z' && winDown && !ctrl && !alt && !shift; }
void SnapDragStart(HWND h) {
    if (!S.snapLayouts) return;
    RECT r{}; GetWindowRect(h, &r); UINT dpi = GetDpiForWindow(h); bool loose = IsZoomed(h) || Arranged(h);   // dragged off a maximized or snapped place, a window changes size by itself
    UiPost([=] { StartDrag(h, r, dpi, loose); });
}
bool SnapDrop(HWND h) {
    if (!S.snapLayouts) return false;
    POINT pt; GetCursorPos(&pt); bool taken = TakeDrop(h, pt, (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0);
    UiPost([h] { if (g_drag.h == h) StopDrag(); }); return taken;
}
void SnapPickerKey() {   // Windows key + Z
    if (!S.snapLayouts) return;
    Picker& p = P(); if (p.Visible() && p.keys) { p.Back(); return; }
    HWND fg = GetForegroundWindow(); if (fg) fg = GetAncestor(fg, GA_ROOT); if (!fg) return;
    if (ws why = SnapSkipReason(Look(fg)); !why.empty()) { Log(L"snap layouts: skipped: %s", why.c_str()); return; }
    if (GameFullscreenUp()) { Log(L"snap layouts: skipped, a full-screen game is up"); return; }
    ClosePanels(); StopDrag(); p.Hide();
    HMONITOR h = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
    for (auto& m : Monitors()) if (m.h == h) { p.target = fg; p.keys = true; p.Show(m); ForceForeground(p.hwnd); return; }
}

// ---------- self-test: everything on its own windows, far off every screen ----------
static int g_testMoves = 0;
static LRESULT CALLBACK TestProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_WINDOWPOSCHANGED) g_testMoves++;
    if (m == WM_GETMINMAXINFO) { ((MINMAXINFO*)l)->ptMaxTrackSize = {20000, 20000}; return 0; }   // the pretend screen is 1080 high; a smaller real one must not cap the window
    if (m == WM_DPICHANGED) { auto* r = (const RECT*)l; SetWindowPos(h, nullptr, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE); return 0; }   // as a scaling-aware app does
    return DefWindowProcW(h, m, w, l);
}
// Only the given windows: work earlier tests left queued for the UI window must not run in the middle of ours.
static void Pump(HWND a, HWND b = nullptr) { for (int i = 0; i < 10; i++) { MSG m; for (HWND h : {a, b}) while (h && PeekMessageW(&m, h, 0, 0, PM_REMOVE)) { TranslateMessage(&m); DispatchMessageW(&m); } Sleep(5); } }
void SnapSelfTest(const std::function<void(const wchar_t*, bool, const ws&)>& check) {
    {   // zones tile the work area exactly, on every kind of screen
        struct { RECT w; float sc; int sets; } cases[] = {{{0, 0, 1920, 1032}, 1.f, 5}, {{-2880, -417, 0, 1407}, 2.f, 5}, {{0, 0, 1280, 752}, 1.5f, 4}, {{0, 0, 1080, 1860}, 1.f, 5}, {{1920, -200, 2721, 1131}, 1.25f, 4}};
        bool ok = true; ws d;
        for (auto& c : cases) {
            auto sets = SnapSets((c.w.right - c.w.left) / c.sc, (c.w.bottom - c.w.top) / c.sc); if ((int)sets.size() != c.sets) { ok = false; d += Fmt(L"%d layouts on %s; ", (int)sets.size(), R(c.w).c_str()); }
            for (auto& set : sets) {
                long long area = 0; std::vector<RECT> z; for (auto& f : set) z.push_back(SnapZoneRect(c.w, f));
                for (size_t i = 0; i < z.size(); i++) { area += (long long)(z[i].right - z[i].left) * (z[i].bottom - z[i].top); RECT x; for (size_t j = i + 1; j < z.size(); j++) if (IntersectRect(&x, &z[i], &z[j])) ok = false; if (z[i].left < c.w.left || z[i].top < c.w.top || z[i].right > c.w.right || z[i].bottom > c.w.bottom) ok = false; }
                if (area != (long long)(c.w.right - c.w.left) * (c.w.bottom - c.w.top)) { ok = false; d += L"gap on " + R(c.w) + L"; "; }
            }
        }
        std::vector<RECT> grid{{0, 0, 10, 10}, {10, 0, 20, 10}, {0, 10, 10, 20}, {10, 10, 20, 20}};
        ok = ok && SnapNext(grid, 0, VK_RIGHT) == 1 && SnapNext(grid, 0, VK_DOWN) == 2 && SnapNext(grid, 3, VK_UP) == 1 && SnapNext(grid, 0, VK_LEFT) == 0 && SnapNext(grid, -1, VK_LEFT) == 0;
        check(L"snap layouts: zones fill the work area with no gap or overlap; arrows move between them", ok, d);
    }
    {
        SnapWin good; good.visible = true; good.style = WS_OVERLAPPEDWINDOW; good.cls = L"Notepad";
        auto with = [&](auto change) { SnapWin w = good; change(w); return !SnapSkipReason(w).empty(); };
        bool ok = SnapSkipReason(good).empty() && with([](SnapWin& w) { w.style &= ~WS_THICKFRAME; }) && with([](SnapWin& w) { w.elevated = true; }) && with([](SnapWin& w) { w.ex = WS_EX_TOOLWINDOW; })
            && with([](SnapWin& w) { w.own = true; }) && with([](SnapWin& w) { w.minimised = true; }) && with([](SnapWin& w) { w.hung = true; }) && with([](SnapWin& w) { w.visible = false; }) && with([](SnapWin& w) { w.cls = L"Progman"; });
        check(L"snap layouts: fixed-size, administrator, tool, hidden, hung, Windows' and DeskBar's own windows are left alone", ok, L"");
        check(L"snap layouts: only plain Windows key + Z, only when switched on",
            SnapKeyIsOurs('Z', true, false, false, false, true) && !SnapKeyIsOurs('Z', true, false, false, false, false) && !SnapKeyIsOurs('Z', false, false, false, false, true) && !SnapKeyIsOurs('Z', true, true, false, false, true) && !SnapKeyIsOurs('X', true, false, false, false, true), L"");
    }
    {   // Windows' setting is put back as it was (on a test key, never the real one)
        const wchar_t* key = L"Software\\DeskBar3\\SelfTestSnap"; RegDeleteKeyW(HKEY_CURRENT_USER, key);
        auto get = [&](const wchar_t* name) { DWORD v = 0, n = sizeof v; return RegGetValueW(HKEY_CURRENT_USER, key, name, RRF_RT_REG_DWORD, nullptr, &v, &n) == 0 ? (long)v : -1L; };
        bool ok = !SnapBarSet(false, key) && get(kSnapBar) == -1;                                              // never on: untouched
        SnapBarSet(true, key); ok = ok && get(kSnapBar) == 0; SnapBarSet(true, key); SnapBarSet(false, key); ok = ok && get(kSnapBar) == -1 && get(kSnapBarPrev) == -1;   // was missing: missing again
        auto set = [&](DWORD v) { RegSetKeyValueW(HKEY_CURRENT_USER, key, kSnapBar, REG_DWORD, &v, sizeof v); };
        set(1); SnapBarSet(true, key); SnapBarSet(true, key); SnapBarSet(false, key); ok = ok && get(kSnapBar) == 1;
        set(0); SnapBarSet(true, key); SnapBarSet(false, key); ok = ok && get(kSnapBar) == 0;               // already off before: stays off
        SnapBarSet(true, key); set(1); SnapBarSet(false, key); ok = ok && get(kSnapBar) == 1 && get(kSnapBarPrev) == -1;   // switched back on by hand: left
        check(L"snap layouts: Windows' own snap bar setting is saved and put back", ok, L"");
        set(1); ok = true;
        for (int i = 0; i < 3; i++) { SnapBarSet(true, key); ok = ok && get(kSnapBar) == 0 && get(kSnapBarPrev) == 1 && SnapBarSet(false, key) && get(kSnapBar) == 1; }   // start, quit
        SnapBarSet(true, key); SnapBarSet(true, key); ok = ok && get(kSnapBarPrev) == 1;   // stopped by force (nothing put back), started again: still not our own 0
        SnapBarSet(false, key); ok = ok && get(kSnapBar) == 1;
        RegDeleteKeyW(HKEY_CURRENT_USER, key);
        check(L"snap layouts: quit puts the snap bar back, start turns it off again, the old value survives", ok, L"");
    }
    {   // Explorer told to read Windows' setting again uses what is there (changes no setting; no Explorer shell, as on a build server: nothing to check)
        TellExplorer(5000);
        HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED); int on = ExplorerSnapBar(false); if (SUCCEEDED(com)) CoUninitialize();
        DWORD v = 1, n = sizeof v; RegGetValueW(HKEY_CURRENT_USER, kExplorerAdvanced, kSnapBar, RRF_RT_REG_DWORD, nullptr, &v, &n);
        bool none = on == -1 || (on == -2 && !IsWin11());   // Server and Windows 10 have no snap bar to follow; on Windows 11 "-2" is a real break
        check(L"snap layouts: Explorer's snap bar follows the setting once told", none || on == (v != 0), on == -1 ? ws(L"no Explorer shell here") : Fmt(L"Explorer %d, setting %d", on, (int)v));
    }
    {   // one move, landing exactly; the picker by drag and by keyboard, off screen
        WNDCLASSW wc{}; wc.lpfnWndProc = TestProc; wc.hInstance = GetModuleHandleW(nullptr); wc.lpszClassName = L"DB3.SnapTest"; RegisterClassW(&wc);
        HWND w = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName, L"db3-snap", WS_OVERLAPPEDWINDOW, -30000, -30000, 500, 400, nullptr, nullptr, wc.hInstance, nullptr);
        ShowWindow(w, SW_SHOWNOACTIVATE); Pump(w, P().hwnd);
        Mon m{}; m.bounds = {-30000, -30000, -28080, -28920}; m.work = {-30000, -30000, -28080, -28968}; m.scale = 1;
        RECT to = SnapZoneRect(m.work, {.5f, 0, .5f, 1}); g_testMoves = 0; Place(w, to); Pump(w, P().hwnd); RECT now = Visible(w);
        check(L"snap layouts: the window moves once and lands on the zone", g_testMoves == 1 && EqualRect(&now, &to), Fmt(L"%d moves, %s wanted %s", g_testMoves, R(now).c_str(), R(to).c_str()));

        Picker& p = P(); p.quiet = true; g_drag = {}; g_drag.h = w; GetWindowRect(w, &g_drag.start); RECT start = g_drag.start;
        POINT away{-29000, -29400}, top{-29040, -29999};
        DragAt(away, m); bool hidden = !p.Visible(); DragAt(top, m); bool oneLook = !p.Visible(); DragAt(top, m); bool shown = p.Visible(); Pump(w, P().hwnd);
       
        RECT third = shown && p.cells.size() > 4 ? p.ScreenRect(p.cells[4].v) : RECT{}; POINT on{(third.left + third.right) / 2, (third.top + third.bottom) / 2};
        DragAt(on, m); bool lit = p.sel == 4; bool escaped = TakeDrop(w, on, true); DragAt(on, m);
        g_testMoves = 0; bool unmoved = TakeDrop(w, on, false);   // the window never left its start: a cancelled drag
        Pump(w, P().hwnd); DragAt(on, m); SetWindowPos(w, nullptr, start.left + 40, start.top + 40, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); Pump(w, P().hwnd); g_testMoves = 0;
        bool taken = TakeDrop(w, on, false); Pump(w, P().hwnd); RECT got = Visible(w), want = SnapZoneRect(m.work, p.cells[4].f);
        DragAt(away, m); bool gone = !p.Visible();
        check(L"snap layouts: dragging to the top shows the picker, a drop on a zone moves once, leaving or cancelling moves nothing",
            hidden && oneLook && shown && lit && !escaped && !unmoved && taken && g_testMoves == 1 && EqualRect(&got, &want) && gone,
            Fmt(L"%d%d%d%d esc %d start %d taken %d moves %d %s", hidden, oneLook, shown, lit, escaped, unmoved, taken, g_testMoves, R(got).c_str()));
        g_drag = {}; Arm({});

        p.target = w; p.keys = true; p.Show(m); Pump(w, P().hwnd);
        p.Key('1'); bool inLayout = p.picked == 0; p.Key(VK_ESCAPE); bool back = p.picked == -1 && p.Visible();
        p.Key('1'); g_testMoves = 0; p.Key('2'); Pump(w, P().hwnd); got = Visible(w); want = SnapZoneRect(m.work, {.5f, 0, .5f, 1});
        bool byNumber = !p.Visible() && EqualRect(&got, &want);
        p.keys = true; p.Show(m); p.Key(VK_RIGHT); p.Key(VK_RIGHT); p.Key(VK_RETURN); Pump(w, P().hwnd); got = Visible(w); want = SnapZoneRect(m.work, {.5f, 0, .5f, 1}); bool byArrows = !p.Visible() && EqualRect(&got, &want);
        p.keys = true; p.Show(m); p.Key(VK_ESCAPE); bool closed = !p.Visible();
        check(L"snap layouts: Windows key + Z picker works with numbers, arrows and Esc", inLayout && back && byNumber && byArrows && closed, Fmt(L"%d%d%d%d%d", inLayout, back, byNumber, byArrows, closed));
        Mon tall = m; tall.work = {-30000, -30000, -28920, -28128}; p.keys = false; p.Show(tall); Pump(w, P().hwnd); p.Hide();
        {   // closed by Alt+F4: the next opening must still draw into its own window
            p.keys = true; p.target = w; p.Show(m); SendMessageW(p.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0); Pump(w, P().hwnd);
            bool closed4 = !p.Visible(); p.keys = true; p.target = w; p.Show(m); Pump(w, P().hwnd);
            bool draws = p.rt && p.rt->GetHwnd() == p.hwnd; p.Hide();
            check(L"snap layouts: Alt+F4 closes the picker and it draws again next time", closed4 && draws, Fmt(L"closed %d draws %d", closed4, draws));
        }
        {   // the window closed while the picker was up: picking a zone closes the picker
            HWND gone = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_OVERLAPPEDWINDOW, -30000, -30000, 300, 200, nullptr, nullptr, wc.hInstance, nullptr);
            p.keys = true; p.target = gone; p.Show(m); DestroyWindow(gone); p.Choose(0); bool shut = !p.Visible(); p.Hide();
            check(L"snap layouts: choosing a zone for a window that has closed closes the picker", shut, L"");
        }
        DestroyWindow(w); p.quiet = false;
        // These two need real screens: the self-test runs on a desktop nobody sees.
        auto mons = Monitors();
        auto make = [&](const Mon& on) { HWND h = CreateWindowExW(0, wc.lpszClassName, L"db3-snap-real", WS_OVERLAPPEDWINDOW, on.work.left + 100, on.work.top + 100, 800, 600, nullptr, nullptr, wc.hInstance, nullptr); ShowWindow(h, SW_SHOWNOACTIVATE); Pump(h); return h; };
        {
            bool ok = true; ws d;
            for (auto& on : mons) {
                HWND h = make(on); ShowWindow(h, SW_SHOWMAXIMIZED); Pump(h); bool was = IsZoomed(h);
                RECT want = SnapZoneRect(on.work, {.5f, 0, .5f, 1}); Place(h, want); Pump(h); RECT at = Visible(h);
                if (!was || IsZoomed(h) || !EqualRect(&at, &want)) { ok = false; d += Fmt(L"max %d->%d %s wanted %s; ", was, IsZoomed(h), R(at).c_str(), R(want).c_str()); }
                DestroyWindow(h);
            }
            check(L"snap layouts: a maximized window goes straight into the zone, on every screen", ok, d);
        }
        {
            bool ok = true; ws d; int pairs = 0;
            for (auto& a : mons) for (auto& b : mons) {
                if (a.scale == b.scale) continue; pairs++;
                HWND h = make(a); RECT want = SnapZoneRect(b.work, {.5f, 0, .5f, 1}); Place(h, want); RECT at{}; for (int n = 0; n < 40 && !EqualRect(&at, &want); n++) { Pump(h); at = Visible(h); }
                if (!EqualRect(&at, &want)) { ok = false; d += Fmt(L"%.2f->%.2f %s wanted %s; ", a.scale, b.scale, R(at).c_str(), R(want).c_str()); }
                DestroyWindow(h);
            }
            check(L"snap layouts: a window moved to a screen with other scaling lands on the zone", ok, d + Fmt(L"(%d pairs)", pairs));
        }
    }
}
