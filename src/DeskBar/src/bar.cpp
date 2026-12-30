#include "pch.h"
#include "bar.h"
#include "search.h"
#include <shobjidl.h>

ws g_devScreen = L"surface";
static void BarRegisterDrop(Bar* b);
static std::vector<std::unique_ptr<Bar>> g_bars;
static std::vector<ws> g_order;                       // first-seen order of unpinned groups, so buttons don't reshuffle
static ws g_monSig;
static const float kBarH = 48;

// ======================================================================= entries
static std::vector<Entry> BuildEntries(const WinSnap& snap) {
    std::vector<Entry> out; std::vector<char> used(snap.list.size(), 0);
    for (auto& pe : S.taskbarPins) {
        Entry e; e.pin = ResolvePin(pe); e.key = L"p:" + pe; e.pinned = true; e.name = e.pin.name; e.iconKey = e.pin.iconKey;
        for (size_t j = 0; j < snap.list.size(); j++) if (!used[j] && PinMatchesWindow(e.pin, snap.list[j])) { used[j] = 1; e.wins.push_back(snap.list[j]); }
        out.push_back(std::move(e));
    }
    std::map<ws, Entry> groups; std::vector<ws> present;
    for (size_t j = 0; j < snap.list.size(); j++) if (!used[j]) {
        auto& w = snap.list[j]; ws k = WinGroupKey(w); auto it = groups.find(k);
        if (it == groups.end()) { Entry e; e.key = k; e.name = WinGroupName(w); e.iconKey = WinIconKey(w); it = groups.emplace(k, e).first; present.push_back(k); }
        it->second.wins.push_back(w);
    }
    std::erase_if(g_order, [&](const ws& k) { return !groups.count(k); });
    for (auto it = present.rbegin(); it != present.rend(); ++it) if (std::find(g_order.begin(), g_order.end(), *it) == g_order.end()) g_order.push_back(*it);
    for (auto& k : g_order) out.push_back(std::move(groups[k]));
    return out;
}

// ======================================================================= Start button
struct StartBtn : View {
    float s = 1; bool was = false;
    StartBtn() { fw = 44; fh = 40; margin = Thick(2, 0); va = Al::Center; ha = Al::Start; hit = true; radius = 4; bgHover = SolidB(K::White, 0x1A); bgPress = SolidB(K::White, 0x10); tip = L"Start"; }
    void PaintContent(Gfx& g) override {
        if (pressed != was) { was = pressed; Anim(this, &s, pressed ? 0.84f : 1.f, pressed ? 80 : 140); }
        float cx = rc.cx(), cy = rc.cy(), u = 22 * s; Rf r = Rf::XYWH(cx - u / 2, cy - u / 2, u, u);
        float q = 10.2f * s, gp = 11.8f * s; Brush b = LinearB(0, 0, 1, 1, {{0, Col(0x7BD3FF)}, {1, Col(0x1F9CF0)}});
        for (int i = 0; i < 4; i++) { Rf c = Rf::XYWH(r.l + (i & 1) * gp, r.t + (i >> 1) * gp, q, q); g.Fill(c, b, 1); }
    }
};
struct TaskViewBtn : View {   // Task view: two cards, one behind the other (the picture Windows' own button has); opens Windows' own Task view
    TaskViewBtn() { fw = 40; fh = 40; margin = Thick(0, 0, 2, 0); va = Al::Center; ha = Al::Start; hit = true; radius = 4; bgHover = SolidB(K::White, 0x1A); bgPress = SolidB(K::White, 0x10); tip = L"Task view"; accName = L"Task view"; }
    void PaintContent(Gfx& g) override {
        float cx = rc.cx(), cy = rc.cy(); D2D1_COLOR_F c = Col(K::White, 0xE0);
        Rf back = Rf::XYWH(cx - 8, cy - 8, 12, 9), front = Rf::XYWH(cx - 4, cy - 1.5f, 12, 9);
        g.Stroke(back, c, 2, 1.4f); g.FillC(front.Inset(-1.5f), Col(K::Bar, 0xFF), 3); g.Stroke(front, c, 2, 1.4f);   // the front card hides the corner of the back one
    }
};
struct Strip : View {       // show-desktop strip at the far right
    Strip() { fw = 8; hit = true; bg = SolidB(K::White, 0x01); tip = L"Show desktop"; onClick = [] { ToggleDesktop(); }; }
    void PaintContent(Gfx& g) override { if (hovered) g.FillC({rc.l, rc.t, rc.l + 1, rc.b}, Col(K::White, 0x50)); }
};

// ======================================================================= TaskBtn
// who this button is, for Windows' recent-files list: (app id, exe)
static std::pair<ws, ws> AppIds(const Entry& e) {
    ws id = e.pinned ? e.pin.aumid : ws(), exe = e.pinned ? e.pin.exe : ws();
    if (!e.wins.empty()) { if (id.empty()) id = e.wins[0].aumid; if (exe.empty()) exe = e.wins[0].exe; }
    return {id, exe};
}
TaskBtn::TaskBtn() {
    fw = 44; fh = 40; margin = Thick(2, 0); va = Al::Center; ha = Al::Start; hit = true; radius = 4;
    onClick = [this] { Click(GetKeyState(VK_SHIFT) & 0x8000); };   // no View-level hover plate: PaintContent draws the one Windows-style plate itself
    onMiddle = [this] { Launch_(); };
    onRight = [this] { Menu(); }; onLong = [this] { Menu(); };
    onHover = [this](bool in) {
        if (S.hoverMagnify) Invalidate();
        if (hoverTimer) { UiKillTimer(hoverTimer); hoverTimer = 0; }
        if (in) {
            auto [id, exe] = AppIds(e); AppRecentWatch(id, exe, true);   // fresh by the time a right-click lands
            if (wnd && wnd->touchLast) return;
            unsigned gen = PreviewCloseGen();   // a click, right-click or drag closes the preview: then this delayed open must not fire
            auto open = [this, gen] { if (hoverTimer) { UiKillTimer(hoverTimer); hoverTimer = 0; } if (gen != PreviewCloseGen() || MenuOpen()) return; PreviewOpen(Req(false), L"hover timer"); };
            if (PreviewShowingFor(L"*")) open(); else hoverTimer = UiTimer(300, open);
        } else PreviewHideSoon();
    };
}
TaskBtn::~TaskBtn() { if (hoverTimer) UiKillTimer(hoverTimer); }
PreviewReq TaskBtn::Req(bool touch) { return {wnd, this, e.key, e.name, e.iconKey, e.wins, touch}; }
void TaskBtn::Update(const Entry& n, HWND fg) {
    e = n; bool act = false, fl = false;
    { auto [id, exe] = AppIds(e); AppRecentWatch(id, exe, false); }
    for (auto& w : e.wins) { if (w.h == fg) act = true; if (w.flashing) fl = true; }
    active = act; flashing = fl && !act;
    float t = e.wins.empty() ? 0 : (active || flashing) ? 16.f : 6.f;
    if (t != indW) { if (indW == 0 || t == 0) { indW = t; } else Anim(this, &indW, t, 160); }
    Invalidate();
}
void TaskBtn::PaintContent(Gfx& g) {
    // hover magnify (setting, mouse only: a tap must not leave an icon swollen): the icon swells with a spring, the button itself keeps its size so nothing moves under the pointer
    // Only the icon under the mouse grows (the tester: neighbours swelling too was unwanted), on a smooth sine curve instead of the springy overshoot.
    int big = S.hoverMagnify && !wnd->touchLast && hovered ? 2 : 0;
    // a press dips the icon to 90% of the size it has (it used to drop a magnified icon from 1.4 straight to 0.84 and bounce it back: the snap after a click)
    if (wasP != pressed || wasBig != big) { wasP = pressed; wasBig = big; float base = big == 2 ? 1.4f : big == 1 ? 1.14f : 1.f; Anim(this, &iconScale, pressed ? base * (S.hoverMagnify ? 0.9f : 0.84f) : base, pressed ? 90 : big ? 280 : 240, pressed ? Ease::CubicOut : S.hoverMagnify ? Ease::SineInOut : Ease::Spring); }
    float cx = rc.cx(), cy = rc.cy(); bool multi = e.wins.size() > 1;
    if (flashing) g.FillC(rc, Col(K::Flash, 0x55), 4);
    // Windows' own look, measured from its taskbar (two screenshots): ONE soft plate 35.5 x 39 behind the icon when the button is hovered, pressed or (with several windows)
    // active, and for an app with several windows a second card behind it of which 3 units peek out on the right, 2 units clear of the plate. The whole group is centred
    // on the icon. (The first version drew this stack inside DeskBar's own, bigger hover plate: a box in a box.)
    D2D1_COLOR_F fill = Col(K::White, 0x0F), edge = Col(K::White, 0x14);
    if (multi) {
        Rf second = Rf::XYWH(cx - 15.f, cy - 19.f, 35.5f, 38.f);
        g.PushClip(Rf::XYWH(cx + 17.5f, cy - 21.f, 4.f, 42.f)); g.FillC(second, fill, 5); g.Stroke(second, edge, 5, 1); g.PopClip();
    }
    if (pressed || (multi && active) || (hovered && !S.hoverMagnify)) {   // a magnified icon stands on its own, as in a dock
        Rf plate = Rf::XYWH(multi ? cx - 20.f : cx - 17.75f, cy - 19.5f, 35.5f, 39.f);
        g.FillC(plate, pressed ? Col(K::White, 0x09) : fill, 5); g.Stroke(plate, edge, 5, 1);
    }
    float isz = 24 * iconScale; cy -= std::max(0.f, iconScale - 1) * 14; Rf ir = Rf::XYWH(cx - isz / 2, cy - isz / 2, isz, isz);   // a magnified icon also rises out of the bar
    ImgP im = IconGet(e.iconKey, (int)lroundf((S.hoverMagnify ? 32 : 24) * g.scale));   // magnified icons are drawn from the bigger image, not stretched
    if (im) g.Image(*im, ir);
    else { g.Circle(cx, cy, 13 * iconScale, Col(K::White, 0x40)); ws l = e.name.empty() ? L"?" : ws(1, towupper(e.name[0])); g.Text(l, Rf::XYWH(cx - 13, cy - 13, 26, 26), FText(13), Col(K::White), TA::Center); }
    if (dot) {   // a ring in the bar's colour keeps the dot clear of the icon
        float dx = cx + isz / 2 - 2, dy = cy - isz / 2 + 2; g.Circle(dx, dy, 5.5f, Col(K::Bar)); g.Circle(dx, dy, 4.f, Col(K::Accent));
    }
    int ps = 0; float frac = 0;
    if (TaskProgressFor(e.wins, ps, frac)) {   // as Windows: the progress bar takes the running mark's place (green, yellow paused, red failed)
        float y = rc.b - 1 - 3, l = cx - 12, r = cx + 12; g.FillC({l, y, r, y + 3}, Col(K::White, 0x38), 1.5f);
        D2D1_COLOR_F c = ps == 8 ? Col(K::Amber) : ps == 4 ? Col(0xFF6B6B) : Col(K::Charge);
        if (ps == 1) { float a = l - 8 + (Now() % 1200) / 1200.f * 32; g.FillC({std::max(a, l), y, std::min(a + 8, r), y + 3}, c, 1.5f); }
        else if (frac > 0) g.FillC({l, y, l + 24 * frac, y + 3}, c, 1.5f);
    } else if (indW > 0.1f) {
        float y = rc.b - 1 - 3; D2D1_COLOR_F c = flashing ? Col(K::Flash) : active ? Col(K::Accent) : Col(K::White, 0xB0);
        g.FillC({cx - indW / 2, y, cx + indW / 2, y + 3}, c, 1.5f);   // always ONE mark, as in Windows: the several-windows cue is the second card above
    }
}
void TaskBtn::Launch_() {
    uint64_t t = Now(); if (t - launchedAt < 1500) return; launchedAt = t;
    ws tgt = e.pinned ? e.pin.launch : ws();
    if (tgt.empty() && !e.wins.empty()) { auto& w = e.wins[0]; tgt = (!w.aumid.empty() && w.aumid.find(L'!') != ws::npos) ? L"shell:AppsFolder\\" + w.aumid : w.exe; }
    if (!tgt.empty()) Launch(tgt);
}
void TaskBtn::Click(bool shift) {
    PreviewClose();
    if (e.wins.empty() || shift) { Launch_(); return; }
    HWND fg = GetForegroundWindow();
    if (e.wins.size() == 1) {
        auto& w = e.wins[0];
        if (fg == w.h && !IsIconic(w.h)) ShowWindow(w.h, SW_MINIMIZE); else ForceForeground(w.h);
        WinTrackerPoke(); return;
    }
    bool inGroup = false; for (auto& w : e.wins) if (w.h == fg) inGroup = true;
    if (wnd->touchLast || inGroup) { PreviewOpen(Req(wnd->touchLast), L"click"); return; }
    ForceForeground(e.wins[0].h); WinTrackerPoke();   // most recently used (top of the z-order)
}
void TaskBtn::CycleWindow(float dir) {
    if (e.wins.size() < 2) return;
    std::vector<HWND> hs; for (auto& w : e.wins) hs.push_back(w.h); std::sort(hs.begin(), hs.end());
    HWND fg = GetForegroundWindow(); size_t i = std::find(hs.begin(), hs.end(), fg) - hs.begin();
    i = i >= hs.size() ? 0 : (i + (dir > 0 ? hs.size() - 1 : 1)) % hs.size();   // wheel up = previous
    ForceForeground(hs[i]); WinTrackerPoke();
}
bool TaskBtn::OnWheel(float d, float, float) { if (e.wins.size() < 2) return false; if (int s = WheelStep(d)) CycleWindow((float)s); return true; }
void TaskBtn::Menu() {
    PreviewClose();
    std::vector<MenuItem> m; auto self = e; auto* bar = (Bar*)wnd;
    m.push_back({self.name, 0xE8A7, [this] { Launch_(); }});
    if (e.pinned) m.push_back({L"Run as administrator", 0xE7EF, [self] { Launch(self.pin.launch, L"", true); }});
    if (RecentTracking()) {   // up to 5 recent files: Windows' own list for this app, else the files of the types this app opens (both ready in memory, never blocks)
        auto [id, exe] = AppIds(e); std::vector<MenuItem> rec;
        for (auto& d : AppRecentFor(id, exe)) rec.push_back({d.name, (wchar_t)(d.folder ? 0xE8B7 : 0xE8A5), [d, id, exe] { AppRecentOpen(d, id, exe); }, false, false, false, d.hint, true});
        ws exeName = Lower(FileNameOf(exe));
        if (rec.empty() && !exeName.empty()) for (auto& r : RecentCached()) {
            if (Lower(FileNameOf(ExecutableFor(r.ext))) != exeName || std::any_of(S.hiddenRecents.begin(), S.hiddenRecents.end(), [&](const ws& x) { return EqI(x, r.path); })) continue;   // "Remove from list" in Start counts here too
            ws path = r.path; rec.push_back({r.name, 0xE8A5, [path] { Launch(path); }, false, false, false, {}, true}); if (rec.size() >= 5) break;
        }
        if (!rec.empty()) {
            m.push_back({L"Recent", 0, {}, false, false, false, {}, false, true});
            m.insert(m.end(), rec.begin(), rec.end());
        }
    }
    m.push_back({L"", 0, {}, true});
    if (e.pinned) m.push_back({L"Unpin from taskbar", 0xE77A, [self] { std::erase(S.taskbarPins, self.pin.entry); SaveSettingsSoon(); BarsSync(); }});
    else if (!e.wins.empty() && !e.wins[0].exe.empty()) {
        ws ent = (!e.wins[0].aumid.empty() && e.wins[0].aumid.find(L'!') != ws::npos) ? L"app:" + e.wins[0].aumid : e.wins[0].exe;
        m.push_back({L"Pin to taskbar", 0xE718, [ent] { S.taskbarPins.push_back(ent); SaveSettingsSoon(); BarsSync(); }});
    }
    if (!e.wins.empty()) {
        if (Monitors().size() > 1) { auto ws_ = e.wins; m.push_back({L"Send to other screen", 0xE7F4, [ws_] { for (auto& w : ws_) { SendToNextScreen(w.h); break; } }}); }
        auto wins = e.wins;
        m.push_back({L"End task", 0xE71A, [wins] {
            std::set<DWORD> done;
            for (auto& w : wins) {
                ws n = Lower(FileNameOf(w.exe));
                if (n == L"explorer.exe" || n == L"applicationframehost.exe" || n == L"csrss.exe" || n == L"dwm.exe" || n == L"deskbar.exe" || !done.insert(w.pid).second) continue;
                ws cmd = Fmt(L"taskkill.exe /PID %lu /T /F", w.pid); STARTUPINFOW si{sizeof si}; si.dwFlags = STARTF_USESHOWWINDOW; PROCESS_INFORMATION pi{};
                if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) { CloseHandle(pi.hProcess); CloseHandle(pi.hThread); }
            }
        }});
        m.push_back({e.wins.size() > 1 ? Fmt(L"Close all %d windows", (int)e.wins.size()) : L"Close window", 0xE711, [wins] { for (auto& w : wins) PostMessageW(w.h, WM_CLOSE, 0, 0); }});
    }
    int rows = (int)m.size(); MenuShow(std::move(m), wnd->ScreenRect(this), !g_dev, wnd->scale); (void)bar;
}
// drag to reorder (pinned only)
bool TaskBtn::OnDown(float, float, bool) { return false; }
bool TaskBtn::OnPressMove(float x, float) {
    if (!e.pinned || std::fabs(x - wnd->downX) < 10) return false;
    dragging = true; opacity = 0.7f; dragFrom = wnd->downX; PreviewClose(); return true;
}
void TaskBtn::OnDrag(float x, float) { tx = x - dragFrom; Invalidate(); }
void TaskBtn::OnUp(float x, float) {
    float dx = x - dragFrom; dragging = false; opacity = 1; tx = 0; Invalidate();
    int shift = (int)lroundf(dx / 48); if (!shift) return;
    auto it = std::find(S.taskbarPins.begin(), S.taskbarPins.end(), e.pin.entry); if (it == S.taskbarPins.end()) return;
    int from = (int)(it - S.taskbarPins.begin()), to = std::clamp(from + shift, 0, (int)S.taskbarPins.size() - 1);
    ws v = *it; S.taskbarPins.erase(it); S.taskbarPins.insert(S.taskbarPins.begin() + to, v);
    SaveSettingsSoon(); UiPost([] { BarsSync(); });
}

// ======================================================================= Bar
static ws TimeText() { SYSTEMTIME st; GetLocalTime(&st); wchar_t b[64]; GetTimeFormatEx(LOCALE_NAME_USER_DEFAULT, TIME_NOSECONDS, &st, nullptr, b, 64); return b; }
static ws DateText() { SYSTEMTIME st; GetLocalTime(&st); wchar_t b[64]; GetDateFormatEx(LOCALE_NAME_USER_DEFAULT, DATE_SHORTDATE, &st, nullptr, b, 64, nullptr); return b; }

static View* BarBtn(View* parent) {
    auto* b = MkBox(parent, Lay::H); b->fh = 40; b->va = Al::Center; b->ha = Al::Start; b->hit = true; b->radius = 4;
    b->bgHover = SolidB(K::White, 0x22); b->bgPress = SolidB(K::White, 0x14); return b;
}

// The bar's own right-click menu (the self-test checks it still holds Task Manager and the settings window, each with something to run)
std::vector<MenuItem> BarMenuItems() {
    std::vector<MenuItem> m;
    if (UpdateNewer()) m.push_back({L"Update DeskBar (a new version is out)", 0xE896, [] { UpdateNow(); }});
    if (BugReportsOn()) m.push_back({L"Report a bug to Claude", 0xEBE8, [] { OpenBugReport(); }});
    if (FileExists(DeskAppExe(L"DeskDrawer"))) m.push_back({L"DeskDrawer", 0xEC50, [] { Launch(DeskAppExe(L"DeskDrawer")); }});   // the suite's other apps, one right-click away (kept short like Windows' own: DeskTune is the Quick Settings tile, the clipboard is Win+V)
    m.push_back({L"Task Manager", 0xE9D9, [] { Launch(L"taskmgr.exe"); }}); m.push_back({L"Desk settings", 0xE713, [] { OpenSettingsWindow(); }});   // the one settings window for all three apps
    return m;
}
Bar::Bar(HMONITOR m, int index) : hmon(m), idx(index) { noActivate = true; transparent = ThemeIsGlass(CurrentTheme()); }
// ---- screen geometry, kept free of window calls so the self-test can run it on pretend screen layouts (mixed scaling, screens left of / above the main one)
int BarHeightFor(float scale) { return (int)lroundf(48 * scale); }
RECT BarRectOn(const RECT& m, float scale, bool top) { int h = BarHeightFor(scale); return top ? RECT{m.left, m.top, m.right, m.top + h} : RECT{m.left, m.bottom - h, m.right, m.bottom}; }
RECT BarWorkAreaOn(const RECT& m, float scale) { RECT w = m; w.bottom -= BarHeightFor(scale); return w; }
int MainMonIndex(const std::vector<Mon>& mons) { for (size_t i = 0; i < mons.size(); i++) if (mons[i].primary) return (int)i; return 0; }   // the PRIMARY screen, wherever it sits; the leftmost only if none of these is primary

RECT Bar::Target() const {
    MONITORINFO mi{sizeof mi}; RECT b = GetMonitorInfoW(hmon, &mi) ? mi.rcMonitor : mon;   // the screen just went away (unplugged, lid shut): stay where it was until the bars are rebuilt, never a zero-size bar at 0,0
    return BarRectOn(b, scale, g_dev);
}
bool Bar::Init() {
    MONITORINFO mi{sizeof mi}; GetMonitorInfoW(hmon, &mi); mon = mi.rcMonitor; created = Now();
    // born inside its own monitor so Windows gives it that monitor's DPI
    if (!Create(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE, WS_POPUP, mon.left + 10, g_dev ? mon.top + 10 : mon.bottom - 60, 100, 40)) return false;
    if (transparent) ApplyGlass(hwnd);
    View* r = root; r->bg = FadeB(K::Bar); r->lay = Lay::Overlay; r->hit = true;
    if (transparent) { auto* line = MkBox(r); line->fh = 1; line->va = Al::Start; line->bg = SolidB(K::White, 0x1E); }   // glass: a faint light edge along the top, as on Start
    r->onRight = [this] { MenuShow(BarMenuItems(), [] { POINT p; GetCursorPos(&p); return RECT{p.x, p.y, p.x, p.y}; }(), !g_dev, scale); };
    auto* row = MkBox(r, Lay::H);
    left = MkBox(row, Lay::H); left->star = 1; left->pad = Thick(12, 0, 0, 0);
    right = MkBox(row, Lay::H);
    auto* line = MkBox(r); line->fh = 1; line->va = Al::Start; line->bg = SolidB(K::White, 0x14);

    startBtn = left->Add(new StartBtn()); startBtn->onClick = [this] { TogglePanel(Panel::Start, this); };
    startBtn->onRight = [this] { SendKeys({VK_LWIN, 'X'}); };
    taskBtn = left->Add(new TaskViewBtn()); taskBtn->onClick = [] { SendKeys({VK_LWIN, VK_TAB}); }; taskBtn->visible = S.taskViewButton;   // right after Start; off unless Settings > Taskbar turns it on
    WidgetsBuild(this, left);   // widgets sit right after the Start button, before the pins

    // right cluster, left to right
    mediaBox = MkBox(right, Lay::H); mediaBox->visible = false; mediaBox->margin = Thick(0, 0, 8, 0); mediaBox->va = Al::Center; mediaBox->ha = Al::Start; mediaBox->gap = 2;
    {
        auto* info = BarBtn(mediaBox); info->pad = Thick(5); info->gap = 8; info->fh = 36;
        mArt = info->Add(new Pic()); mArt->fw = mArt->fh = 22; mArt->va = Al::Center; mArt->radius = 4; mArt->bg = SolidB(K::White, 0x30);
        auto* col = MkBox(info, Lay::V); col->va = Al::Center;
        mTitle = MkLabel(col, L"", FText(11.5f)); mTitle->maxW = 120; mArtist = MkLabel(col, L"", FText(10), Col(K::White, K::Dim)); mArtist->maxW = 120;
        info->onClick = [] { MediaOpenSource(); };
        auto mk = [&](wchar_t ch, float sz, void (*fn)()) {
            auto* b = MkBox(mediaBox, Lay::Overlay); b->fw = 24; b->fh = 28; b->va = Al::Center; b->hit = true; b->radius = 4; b->bgHover = SolidB(K::White, 0x22);
            auto* g = MkGlyph(b, ch, sz); b->onClick = fn; return g;
        };
        mPrev = mk(0xE892, 10.5f, [] { MediaCmd(2); });
        mPlay = mk(0xE768, 12, [] { MediaCmd(0); });
        mNext = mk(0xE893, 10.5f, [] { MediaCmd(1); });
    }
    trayBox = MkBox(right, Lay::H); trayBox->va = Al::Center; trayBox->ha = Al::Start;
    overflowBtn = BarBtn(right); overflowBtn->fw = 28; overflowBtn->visible = false; overflowBtn->lay = Lay::Overlay; { auto* g = MkGlyph(overflowBtn, 0xE70E, 12); g->ha = Al::Center; g->va = Al::Center; }   // Overlay: the H layout ignores the child's ha
    kbBtn = BarBtn(right); kbBtn->pad = Thick(10, 0); kbBtn->tip = L"Touch keyboard";
    { auto* g = MkGlyph(kbBtn, 0xE765, 16); g->va = Al::Center; }
    kbBtn->visible = GetSystemMetrics(SM_MAXIMUMTOUCHES) > 0 && scale >= 1.5f;
    kbBtn->onClick = [] { ToggleTouchKeyboard(); };
    dmBtn = BarBtn(right); dmBtn->pad = Thick(9, 0); dmBtn->tip = L"DeskMode"; dmBtn->visible = S.dmButton; dmBtn->onClick = [this] { OpenDeskModePanel(this); };
    {   // DeskMode's own icon, from the exe (resource 2)
        static ImgP dmIcon; if (!dmIcon) if (HICON h = (HICON)LoadImageW(GetModuleHandleW(nullptr), MAKEINTRESOURCEW(2), IMAGE_ICON, 32, 32, 0)) { dmIcon = ImgForTheme(ImgFromHIcon(h, 32)); DestroyIcon(h); }
        auto* p = dmBtn->Add(new Pic()); p->fw = p->fh = 16; p->va = Al::Center; p->img = dmIcon;
    }
    langBtn = BarBtn(right); langBtn->pad = Thick(12, 0, 12, 0); langBtn->visible = false; langBtn->onClick = [] { SendKeys({VK_LWIN, VK_SPACE}); };
    lang = MkLabel(langBtn, L"", FText(12)); lang->va = Al::Center;
    statusBtn = BarBtn(right); statusBtn->pad = Thick(10, 0, 10, 0); statusBtn->margin = Thick(0, 0, 2, 0); statusBtn->gap = 12;
    statusBtn->onClick = [this] { TogglePanel(Panel::Quick, this); };
    gNet = MkGlyph(statusBtn, 0xE774, 16); gNet->va = Al::Center; gVol = MkGlyph(statusBtn, 0xE995, 16); gVol->va = Al::Center;
    {
        auto* bt = MkBox(statusBtn, Lay::H); bt->va = Al::Center; bt->gap = 4;
        for (View* v : {(View*)gNet, (View*)gVol, bt}) { v->hit = true; v->onClick = statusBtn->onClick; }   // each icon is its own hover target (its own tooltip) and still opens Quick Settings
        auto* st = MkBox(bt, Lay::Overlay); st->fw = 20; st->fh = 20; st->va = Al::Center;
        gBattFill = st->Add(new BattGlyph(0xEBA0, 16)); gBattOutline = MkGlyph(st, 0xEBA0, 16);
        battPct = MkLabel(bt, L"", FText(12)); battPct->va = Al::Center; bt->tip = L"";
    }
    bellBtn = BarBtn(right); bellBtn->pad = Thick(8, 0); bellBtn->visible = S.notifCentre && S.notifBell; bellBtn->tip = L"Notifications"; bellBtn->onClick = [this] { TogglePanel(Panel::Notif, this); };
    { gBell = MkGlyph(bellBtn, 0xEA8F, 16); gBell->va = Al::Center; }
    clockBtn = BarBtn(right); clockBtn->margin = Thick(0, 0, 8, 0); clockBtn->pad = Thick(10, 0, 10, 0); clockBtn->onClick = [this] { TogglePanel(Panel::Clock, this); };
    { auto* c = MkBox(clockBtn, Lay::V); c->va = Al::Center;
      clockT = MkLabel(c, TimeText(), FText(12)); clockT->ta = TA::Right; clockD = MkLabel(c, DateText(), FText(12)); clockD->ta = TA::Right; }
    right->Add(new Strip())->ha = Al::Start;

    EnsurePlaced(); ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    BarRegisterDrop(this);
    if (!g_dev) Dock::Register(hwnd, mon, HeightPx());
    UpdateStatus(); return true;
}
void Bar::EnsurePlaced() {
    UpdateScale(); RECT t = Target(), c; GetWindowRect(hwnd, &c);
    if (isMain && !g_dev) TrayPlace(t);   // the stand-in Shell_TrayWnd sits over the MAIN screen's bar: apps read its place to put their tray pop-ups and notices there (it used to follow the leftmost bar, so with the Surface docked left of the LG they opened on the Surface)
    if (!EqualRect(&t, &c)) SetWindowPos(hwnd, HWND_TOPMOST, t.left, t.top, t.right - t.left, t.bottom - t.top, SWP_NOACTIVATE | (hiddenFs ? SWP_HIDEWINDOW : 0));
    UpdateScale();
}
void Bar::Sync(const std::vector<Entry>& es, HWND fg) {
    std::vector<TaskBtn*> next;
    for (auto& e : es) {
        TaskBtn* b = nullptr; for (auto* x : btns) if (x->e.key == e.key) { b = x; break; }
        if (!b) b = new TaskBtn();
        next.push_back(b);
    }
    std::vector<View*> kids{startBtn, taskBtn}; for (auto& w : widgetViews) kids.push_back(w.second);
    for (size_t i = 0; i < es.size(); i++) kids.push_back(next[i]);
    for (auto* x : btns) if (std::find(next.begin(), next.end(), x) == next.end()) { x->parent = nullptr; delete x; }
    for (auto* b : next) if (!b->parent) { b->parent = left; b->SetWnd(this); }
    left->kids = kids; btns = next;
    for (size_t i = 0; i < es.size(); i++) { btns[i]->Update(es[i], fg); btns[i]->pinIndex = es[i].pinned ? (int)i : -1; }
    Relayout();
}
void BattShow(BattGlyph* fill, Glyph* outline, const BattState& b) {
    int lv = b.present ? (int)lroundf(b.pct / 10.f) : 10; wchar_t base = b.present && b.charging ? 0xEBAB : 0xEBA0;
    bool plug = b.present && b.ac && !b.charging;
    fill->Set(base + lv); fill->SetPlug(plug); outline->Set(base); outline->Show(b.present && !plug && (b.charging || b.saver));   // Show, not visible =: a hidden view is never placed, so switching it on needs a new layout (else all green)
    fill->col = b.present && b.charging ? Col(K::Charge) : b.present && b.saver ? Col(K::Amber) : Col(K::White);
}
void Bar::UpdateStatus() {
    NetState n = NetSnap(); wchar_t gn;
    if (n.airplane) gn = 0xE709;
    else switch (n.kind) { case NetState::WiFi: gn = n.bars <= 1 ? 0xE872 : n.bars == 2 ? 0xE873 : n.bars == 3 ? 0xE874 : 0xE701; break; case NetState::Ether: gn = 0xE839; break; case NetState::Other: gn = 0xE774; break; default: gn = 0xF384; }
    gNet->Set(gn);
    VolState v = Volume(); gVol->Set(v.muted || v.vol < 0.001f ? 0xE74F : v.vol < 0.34f ? 0xE993 : v.vol < 0.67f ? 0xE994 : 0xE995);
    { int n = NotifCount(); gBell->col = n > 0 ? Col(K::Accent) : Col(K::White); bellBtn->tip = n > 0 ? Fmt(L"Notifications\n%d new", n) : ws(L"Notifications"); bellBtn->Show(S.notifCentre && S.notifBell); }
    BattState b = Battery(); View* bt = battPct->parent;
    bt->Show(b.present);
    if (b.present) {
        BattShow(gBattFill, gBattOutline, b);
        battPct->visible = S.showBatteryPercent; battPct->Set(Fmt(L"%d%%", b.pct));
    }
    // one tooltip per icon: a bold title, then details (see TipShow)
    ws nt = n.airplane ? L"Airplane mode" : n.kind == NetState::None ? L"Not connected" : n.name.empty() ? (n.kind == NetState::WiFi ? L"Wi-Fi" : L"Ethernet") : n.name;
    if (!n.airplane && n.kind != NetState::None) { nt += L"\n" + n.status; if (n.kind == NetState::WiFi) nt += Fmt(L" \u00B7 %d of 4 bars", n.bars); else if (n.kind == NetState::Ether) nt += L" \u00B7 Ethernet"; if (!n.ip.empty()) nt += L" \u00B7 " + n.ip; }
    gNet->tip = nt;
    gVol->tip = (v.ok ? (v.device.empty() ? ws(L"Speakers") : v.device) : ws(L"Volume")) + L"\n" + (!v.ok ? ws(L"No output device") : v.muted ? ws(L"Muted") : Fmt(L"%d%%", (int)lroundf(v.vol * 100)));
    if (b.present) {
        ws d = b.charging ? L"Charging" : b.ac ? (b.pct >= 100 ? L"Fully charged" : L"Plugged in, not charging") : b.secsLeft > 0 ? Fmt(L"%d hr %d min left", b.secsLeft / 3600, b.secsLeft % 3600 / 60) : L"On battery";
        bt->tip = Fmt(L"Battery\n%d%% \u00B7 %s", b.pct, d.c_str()) + (b.saver ? L" \u00B7 Energy saver" : L"");
    }
}
// The wheel or a touchpad over the volume icon. The target is kept here while scrolling: Volume() answers a moment late, and reading it for each of a
// touchpad's many small steps lost most of them.
void Bar::VolumeWheel(float d) {
    static float target = 0; static uint64_t at = 0; static ws dev;
    VolState v = Volume(); if (!v.ok || d == 0) return;
    if (Now() - at > 600 || v.device != dev) { target = v.vol * 100; dev = v.device; }   // another output took over mid-scroll: start from ITS level
    at = Now(); target = std::clamp(target + WheelPercent(d), 0.f, 100.f);
    AudioSetVolume(target / 100, d > 0);   // up unmutes, down leaves it muted
    bool muted = v.muted && d < 0;
    gVol->Set(muted || target < 0.1f ? 0xE74F : target < 34 ? 0xE993 : target < 67 ? 0xE994 : 0xE995);
    gVol->tip = (v.device.empty() ? ws(L"Volume") : v.device) + L"\n" + Fmt(L"%d%%", (int)lroundf(target)) + (muted ? L" \u00B7 Muted" : L"");
    TipShow(this, gVol);
    UiOnce(1500, [] { POINT c; DWORD pid = 0; GetCursorPos(&c); GetWindowThreadProcessId(WindowFromPoint(c), &pid); if (pid != GetCurrentProcessId() && Now() - at >= 1400) TipHide(); });   // no pointer on the bar to close it by leaving
}
void Bar::UpdateMedia() {
    MediaState m = Media(); bool show = S.showMedia && m.active; mediaBox->Show(show); if (!show) { lastMedia.clear(); return; }
    bool compact = (mon.right - mon.left) / scale < 1600;
    ws sig = Fmt(L"%d|%d|%d|%p|", (int)compact, (int)m.playing, (int)m.artist.empty(), (void*)m.art.get()) + m.title + L"|" + m.artist;   // runs 4x a second: only re-lay-out when something changed
    if (sig == lastMedia) return; lastMedia = sig;
    mArt->fw = mArt->fh = compact ? 18.f : 22.f; mTitle->maxW = mArtist->maxW = compact ? 84.f : 120.f; mArtist->visible = !compact && !m.artist.empty();
    mTitle->Set(m.title); mArtist->Set(m.artist); mArt->img = m.art; mPlay->Set(m.playing ? 0xE769 : 0xE768); Relayout();
}
void Bar::Tick() {
    ws c = TimeText() + DateText();
    if (c != lastClock) { lastClock = c; clockT->Set(TimeText()); clockD->Set(DateText()); }
    ws k = KeyboardLabel(GetForegroundWindow()); langBtn->Show(!k.empty()); lang->Set(k); dmBtn->Show(S.dmButton);
    UpdateMedia();
    ws who; bool fs = IsFullscreenOn(mon, &who, hiddenFs);
    if (fs != hiddenFs) { hiddenFs = fs; Log(L"bar %d: %s %s", idx, fs ? L"hidden by fullscreen window" : L"shown again, fullscreen window gone", who.c_str()); if (fs) SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_HIDEWINDOW); else SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW); }
    if (!hiddenFs && (!IsWindowVisible(hwnd) || IsIconic(hwnd))) { Log(L"bar %d was hidden without a reason (rotation / display change?), shown again", idx); ShowWindow(hwnd, SW_SHOWNOACTIVATE); EnsurePlaced(); }
    if (!hiddenFs && !(GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST)) { Log(L"bar %d lost its topmost status, restored", idx); SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }   // an app window drawn over the bar (even just its shadow) means the bar dropped out of the topmost layer
    // Windows can leave the bar flagged topmost yet stacked under a normal window (seen live 2026-12-06: maximized Claude above the bar, its bottom resize edge
    // answering presses on the bar; only a restart cleared it before). Any visible non-topmost window above the bar = re-assert.
    if (!hiddenFs) for (HWND a = GetWindow(hwnd, GW_HWNDPREV); a; a = GetWindow(a, GW_HWNDPREV))
        if (IsWindowVisible(a) && !(GetWindowLongPtrW(a, GWL_EXSTYLE) & WS_EX_TOPMOST)) {
            // A window that keeps coming back over the bar (an overlay, a game helper) must not make the bar flip its z-order four times a second: after 4 re-raises
            // within 10 s it is done at most every 10 s, and logged once per spell, not once per tick.
            static uint64_t first[8], lastAt[8]; static int count[8]; int k = idx & 7; uint64_t n = Now();
            if (n - first[k] > 10000) { first[k] = n; count[k] = 0; }
            if (count[k] >= 4 && n - lastAt[k] < 10000) { if (count[k] == 4) { count[k] = 5; Log(L"bar %d: stacked under a window again and again: re-raising at most 4 times in 10 s now", idx); } break; }
            if (count[k]++ < 4) { wchar_t cls[64] = L""; GetClassNameW(a, cls, 64); Log(L"bar %d was stacked under a normal window (%s), put back on top", idx, cls); }
            lastAt[k] = n; SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); break; }
    if (!hiddenFs && (Now() - created < 6000 || (Now() / 250) % 4 == 0)) EnsurePlaced();
}
LRESULT Bar::Proc(UINT m, WPARAM w, LPARAM l) {
    switch (m) {
    case WM_LBUTTONDOWN: swipeX = GET_X_LPARAM(l) / scale; swipeY = GET_Y_LPARAM(l) / scale; swipeTouch = IsTouchMsg(); break;
    case WM_LBUTTONUP: {
        float x = GET_X_LPARAM(l) / scale, y = GET_Y_LPARAM(l) / scale;
        if (swipeTouch && swipeY - y > 24 && std::fabs(x - swipeX) < 80) {   // swipe up: Start, or Quick Settings near the right edge
            bool quick = (client.w - swipeX) < 300; swipeTouch = false;
            Wnd::Proc(m, w, l); TogglePanel(quick ? Panel::Quick : Panel::Start, this); return 0;
        }
        break;
    }
    case WM_SIZE:   // another program minimised the bar ("minimise everything" tools, screen control): come straight back; behind a full-screen app just hide, Tick brings it back after
        if (w == SIZE_MINIMIZED) { Log(L"bar %d was minimised from outside, %s", idx, hiddenFs ? L"kept hidden" : L"restored"); ShowWindowAsync(hwnd, hiddenFs ? SW_HIDE : SW_SHOWNOACTIVATE); }
        break;
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
    case WM_CLOSE: return 0;   // Alt+F4 while the search box has the keyboard: the bar is not something to close
    case WM_ENDSESSION: if (w && !g_dev) { SnapLayoutsRemove(); LayoutGoBack(); if (!(l & ENDSESSION_CLOSEAPP)) StayAwakeEnd(); } return 0;   // signing out or shutting down
    case WM_MOUSEWHEEL: {   // the icon and half the gap beside it, the bar's full height
        POINT p{GET_X_LPARAM(l), GET_Y_LPARAM(l)}; RECT r = ScreenRect(gVol); int pad = (int)(6 * scale);
        if (p.x >= r.left - pad && p.x < r.right + pad) { VolumeWheel(GET_WHEEL_DELTA_WPARAM(w) / 120.f); return 0; }
        break;
    }
    case WM_APP + 0x55:   // appbar notification from Windows; ABN_POSCHANGED (1): the work area was recomputed (rotation, sleep, screen change), an appbar must claim its strip again or Windows leaves it out
        if (w == 1 && !g_dev) Dock::Reserve(hwnd, mon, HeightPx());
        return 0;
    }
    return Wnd::Proc(m, w, l);
}

// ======================================================================= drag and drop onto the bar
// Over a button: hold 550 ms to bring the app forward, drop = open the files with that app (the shortcut's own drop target does it,
// so Store apps work too). Drop a program (.exe / .lnk) anywhere else = pin it.
struct BarDrop : IDropTarget {
    Bar* bar; ULONG refs = 1; TaskBtn* over = nullptr; UINT_PTR hold = 0; ws fileKind;
    BarDrop(Bar* b) : bar(b) {}
    ~BarDrop() { if (hold) UiKillTimer(hold); }
    void Check() { if (over && std::find(bar->btns.begin(), bar->btns.end(), over) == bar->btns.end()) over = nullptr; }   // the app under the cursor closed mid-drag: its button is gone
    HRESULT QueryInterface(REFIID r, void** o) override { if (r == IID_IUnknown || r == IID_IDropTarget) { *o = this; AddRef(); return S_OK; } *o = nullptr; return E_NOINTERFACE; }
    ULONG AddRef() override { return ++refs; } ULONG Release() override { ULONG r = --refs; if (!r) delete this; return r; }
    TaskBtn* At(POINTL pt) { POINT p{pt.x, pt.y}; ScreenToClient(bar->hwnd, &p); View* v = bar->HitTest(p.x / bar->scale, p.y / bar->scale); for (; v; v = v->parent) for (auto* b : bar->btns) if (b == v) return b; return nullptr; }
    static std::vector<ws> Files(IDataObject* d) {
        std::vector<ws> out; FORMATETC fe{CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL}; STGMEDIUM sm{};
        if (SUCCEEDED(d->GetData(&fe, &sm))) { HDROP h = (HDROP)sm.hGlobal; UINT n = DragQueryFileW(h, 0xFFFFFFFF, nullptr, 0); for (UINT i = 0; i < n; i++) { wchar_t b[MAX_PATH]; DragQueryFileW(h, i, b, MAX_PATH); out.push_back(b); } ReleaseStgMedium(&sm); }
        return out;
    }
    void Over(TaskBtn* b) {
        Check(); if (b == over) return; if (hold) { UiKillTimer(hold); hold = 0; } if (over) { over->hovered = false; } over = b; if (b) { b->hovered = true; hold = UiTimer(550, [this] { UiKillTimer(hold); hold = 0; Check(); if (over && !over->e.wins.empty()) { ForceForeground(over->e.wins[0].h); WinTrackerPoke(); } }); }
        bar->Invalidate();
    }
    HRESULT DragEnter(IDataObject* d, DWORD, POINTL pt, DWORD* ef) override { fileKind = L""; for (auto& f : Files(d)) { ws x = ExtOf(f); if (x == L".exe" || x == L".lnk") fileKind = x; } return DragOver(0, pt, ef); }
    HRESULT DragOver(DWORD, POINTL pt, DWORD* ef) override { TaskBtn* b = At(pt); Over(b); *ef = b ? DROPEFFECT_COPY : (!fileKind.empty() ? DROPEFFECT_LINK : DROPEFFECT_NONE); return S_OK; }
    HRESULT DragLeave() override { Over(nullptr); return S_OK; }
    HRESULT Drop(IDataObject* d, DWORD key, POINTL pt, DWORD* ef) override {
        TaskBtn* b = At(pt); Over(nullptr);
        if (b) {
            ws tgt = b->e.pinned ? b->e.pin.launch : (!b->e.wins.empty() ? b->e.wins[0].exe : ws()); ComPtr<IShellItem> it; ComPtr<IDropTarget> dt;
            if (!tgt.empty() && SUCCEEDED(SHCreateItemFromParsingName(tgt.c_str(), nullptr, IID_PPV_ARGS(&it))) && SUCCEEDED(it->BindToHandler(nullptr, BHID_SFUIObject, IID_PPV_ARGS(&dt)))) {
                DWORD e2 = DROPEFFECT_COPY | DROPEFFECT_MOVE | DROPEFFECT_LINK; if (SUCCEEDED(dt->DragEnter(d, key, pt, &e2))) { e2 = *ef; dt->Drop(d, key, pt, &e2); *ef = e2; return S_OK; }
            }
            *ef = DROPEFFECT_NONE; return S_OK;
        }
        for (auto& f : Files(d)) { ws x = ExtOf(f); if ((x == L".exe" || x == L".lnk") && std::none_of(S.taskbarPins.begin(), S.taskbarPins.end(), [&](const ws& p) { return EqI(p, f); })) S.taskbarPins.push_back(f); }
        SaveSettingsSoon(); UiPost([] { BarsSync(); }); *ef = DROPEFFECT_LINK; return S_OK;
    }
};

static void BarRegisterDrop(Bar* b) { auto* dt = new BarDrop(b); RegisterDragDrop(b->hwnd, dt); dt->Release(); }

// ======================================================================= manager
static bool WantMonitor(const Mon& m, const std::vector<Mon>& all) {
    if (!g_dev || g_devScreen == L"all" || all.size() < 2) return true;
    float best = 0; for (auto& a : all) best = std::max(best, a.scale);
    return g_devScreen == L"surface" ? m.scale >= best : m.scale < best || m.primary;
}
void BarsStart() {
    auto mons = Monitors(); g_monSig = MonSignatureOf(mons); int i = 0;
    std::vector<Mon> want; for (auto& m : mons) if (WantMonitor(m, mons)) want.push_back(m);
    int mainAt = MainMonIndex(want);
    for (auto& m : want) { auto b = std::make_unique<Bar>(m.h, i); b->isMain = i++ == mainAt; if (b->Init()) g_bars.push_back(std::move(b)); }
    BarsSync(); TrayRefresh();
}
void BarsRedock() { if (g_dev) return; for (auto& b : g_bars) { if (b->hiddenFs) continue; Dock::Remove(b->hwnd); Dock::Register(b->hwnd, b->mon, b->HeightPx()); } }
void BarsStop() { for (auto& b : g_bars) { RevokeDragDrop(b->hwnd); if (!g_dev) Dock::Remove(b->hwnd); } g_bars.clear(); }   // revoke: the drop target points at the bar
void BarsSync() {
    auto snap = WinSnapshot(); auto es = BuildEntries(*snap);
    for (auto& b : g_bars) b->Sync(es, snap->fg);
    NotifDotsSync();
    std::vector<PinInfo> pins; for (auto& e : es) if (e.pinned) pins.push_back(e.pin);
    static size_t lastN = (size_t)-1; if (pins.size() != lastN) { lastN = pins.size(); SavePinCache(pins); }
}
void BarsTick() { for (auto& b : g_bars) b->Tick(); for (auto& b : g_bars) b->UpdateStatus(); }
void BarsRebuildIfMonitorsChanged() {
    ws sig = MonSignature(); if (sig == g_monSig) return;
    Log(L"monitors changed: %s", sig.c_str()); BarsStop(); BarsStart();
}
Bar* BarOnMonitor(HMONITOR m) { for (auto& b : g_bars) if (b->hmon == m) return b.get(); for (auto& b : g_bars) if (b->isMain) return b.get(); return g_bars.empty() ? nullptr : g_bars[0].get(); }   // no bar on that screen: the main screen's
Bar* BarHere() { POINT c; GetCursorPos(&c); return BarOnMonitor(MonitorFromPoint(c, MONITOR_DEFAULTTOPRIMARY)); }
std::vector<Bar*> AllBars() { std::vector<Bar*> v; for (auto& b : g_bars) v.push_back(b.get()); return v; }
TaskBtn* FindBtn(const ws& key) { for (auto& b : g_bars) for (auto* t : b->btns) if (t->e.key == key) return t; return nullptr; }

// Win+1..9 (Win+Shift+number: a new window). The pins come first in the entries, in the order they sit on the bar.
void PinHotkey(int n, bool shift) {
    if (n < 1 || n > (int)S.taskbarPins.size()) return;
    auto snap = WinSnapshot(); auto es = BuildEntries(*snap); Entry& e = es[n - 1];
    HWND fg = GetForegroundWindow(), root = fg ? GetAncestor(fg, GA_ROOTOWNER) : nullptr;   // one of its dialogs in front counts as the app
    HWND front = nullptr; for (auto& w : e.wins) if ((w.h == fg || w.h == root) && !IsIconic(w.h)) front = w.h;
    PinDo act = PinKeyAction((int)e.wins.size(), front != nullptr, shift);
    Log(L"Win+%s%d: %s, %d windows, action %d", shift ? L"Shift+" : L"", n, e.name.c_str(), (int)e.wins.size(), (int)act);
    PreviewClose(); MenuClose();
    if (act == PinDo::Launch) {
        static uint64_t last[10]; uint64_t now = Now(); if (now - last[n] < 800) return; last[n] = now;
        if (!e.pin.launch.empty()) Launch(e.pin.launch);
        return;
    }
    if (act == PinDo::Minimise) ShowWindowAsync(front, SW_MINIMIZE);
    else if (act == PinDo::Focus) ForceForeground(e.wins[0].h);   // the one used last
    else {
        std::vector<HWND> hs; for (auto& w : e.wins) hs.push_back(w.h); std::sort(hs.begin(), hs.end());
        size_t i = std::find(hs.begin(), hs.end(), front) - hs.begin(); ForceForeground(hs[(i + 1) % hs.size()]);
    }
    WinTrackerPoke();
}
bool TaskbarHasApp(const ws& id) { for (auto& e : S.taskbarPins) if (EqI(e, L"app:" + id)) return true; return false; }
void TaskbarPinApp(const ws& id) { if (!TaskbarHasApp(id)) { S.taskbarPins.push_back(L"app:" + id); SaveSettingsSoon(); BarsSync(); } }
void TaskbarUnpinApp(const ws& id) { std::erase_if(S.taskbarPins, [&](const ws& e) { return EqI(e, L"app:" + id); }); SaveSettingsSoon(); BarsSync(); }

// Non-main screens: Windows doesn't always keep the work area the appbar reserved, so set it ourselves (skipped while a full-screen app is up)
void BarsWorkAreaUpkeep() {
    if (g_dev) return;
    // A full-screen game on ANY screen: hands off every screen. Windows drops the other screen's work area while one is up (log 2026-12-06, Fortnite)
    // and each forced reset below made Explorer pop its taskbar up on that screen every 15 s, and broadcast a settings change into the game.
    // A full-screen app on one screen used to stop the repair on EVERY screen. After a signal drop + replug (17 Dec 2026) the other screen's strip stayed lost and a maximized window ran under the bar.
    // Now: the screen with the full-screen app is left alone; any other screen whose strip is lost gets the quiet appbar re-register only (never SPI_SETWORKAREA or a broadcast: those poked the game and popped Explorer's taskbar up, Fortnite 2026-12-06), at most 3 times per full-screen episode.
    bool anyHidden = false; for (auto& b : g_bars) if (b->hiddenFs) anyHidden = true;
    static int hiddenTries = 0; if (!anyHidden) hiddenTries = 0;
    for (auto& b : g_bars) {
        MONITORINFO mi{sizeof mi}; if (!GetMonitorInfoW(b->hmon, &mi)) continue;   // that screen is gone (the bars rebuild on the next tick): an empty rectangle here would be handed to Windows as the work area
        RECT want = BarWorkAreaOn(mi.rcMonitor, b->scale);
        if (b->hiddenFs) continue;
        if (anyHidden) { if (!EqualRect(&want, &mi.rcWork) && hiddenTries < 3) { hiddenTries++; Log(L"bar %d: work area lost (%d..%d of %d) while another screen has a full-screen window, re-registering quietly (%d/3)", b->idx, (int)mi.rcWork.top, (int)mi.rcWork.bottom, (int)mi.rcMonitor.bottom, hiddenTries); Dock::Remove(b->hwnd); Dock::Register(b->hwnd, b->mon, b->HeightPx()); } continue; }
        if (b->hmon == MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY)) {   // main screen = the PRIMARY one (where Explorer's taskbar lives), not the leftmost: docked, the Surface sits left of the LG and the forced SPI route below made Explorer pop its taskbar up every ~6 s on the LG. Re-claim the strip through the appbar protocol, not SPI_SETWORKAREA. Without the strip, maximized windows run under the bar.
            static int miss = 0; static uint64_t lastForce = 0;
            if (EqualRect(&want, &mi.rcWork)) { miss = 0; continue; }
            Log(L"bar %d (main screen): work area lost (%d..%d of %d), attempt %d", b->idx, (int)mi.rcWork.top, (int)mi.rcWork.bottom, (int)mi.rcMonitor.bottom, miss + 1);
            if (++miss <= 2) { Dock::Remove(b->hwnd); static int refused = 0; if (!Dock::Register(b->hwnd, b->mon, b->HeightPx()) && refused++ < 40) --miss; }   // Explorer still building its taskbar refuses the bar: that try does not count, ask again next second (up to 40 times)   // register again from scratch: re-sending only the position does nothing if Windows forgot the bar
            else if (lastForce == 0 || Now() - lastForce > 60000) { lastForce = Now(); SystemParametersInfoW(SPI_SETWORKAREA, 0, &want, 0); SendNotifyMessageW(HWND_BROADCAST, WM_SETTINGCHANGE, SPI_SETWORKAREA, 0);
            }   // the appbar route was ignored: force it, but never more than once a minute
            continue;
        }
        // Other screens (13 Dec 2026, Surface left of the LG): the appbar registration is REFUSED at start while Explorer is still building its taskbar and this screen was never re-registered, only forced with SPI_SETWORKAREA, which Windows handed back every 15 s (and each force made Explorer's taskbar pop up = the flashing). Same route as the main screen: register again through the appbar protocol first, SPI only as a rare fallback.
        static std::map<int, int> missOther; static std::map<int, uint64_t> lastSpi; int& mo = missOther[b->idx]; uint64_t& last = lastSpi[b->idx];
        if (EqualRect(&want, &mi.rcWork)) { mo = 0; continue; }
        Log(L"bar %d: work area lost (%d..%d of %d), attempt %d", b->idx, (int)mi.rcWork.top, (int)mi.rcWork.bottom, (int)mi.rcMonitor.bottom, mo + 1);
        if (++mo <= 3) { Dock::Remove(b->hwnd); static std::map<int, int> refusedO; if (!Dock::Register(b->hwnd, b->mon, b->HeightPx()) && refusedO[b->idx]++ < 40) --mo; }
        else if (last == 0 || Now() - last > 60000) { last = Now(); Log(L"bar %d: appbar route ignored, forced", b->idx); SystemParametersInfoW(SPI_SETWORKAREA, 0, &want, 0); SendNotifyMessageW(HWND_BROADCAST, WM_SETTINGCHANGE, SPI_SETWORKAREA, 0); }
    }
}
