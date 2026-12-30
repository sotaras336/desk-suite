#include "pch.h"
#include "flyout.h"
#include "widgets.h"
#include <wtsapi32.h>

static int IsoWeek(int y, int m, int d) {
    SYSTEMTIME st{}; st.wYear = (WORD)y; st.wMonth = (WORD)m; st.wDay = (WORD)d;
    FILETIME ft; SystemTimeToFileTime(&st, &ft); FileTimeToSystemTime(&ft, &st);
    int wd = (st.wDayOfWeek + 6) % 7 + 1;                      // Mon=1..Sun=7
    // day of year
    static const int cum[] = {0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334};
    bool leap = (y % 4 == 0 && y % 100 != 0) || y % 400 == 0; int doy = cum[m - 1] + d + (leap && m > 2 ? 1 : 0);
    int w = (doy - wd + 10) / 7;
    auto weeks = [](int yy) { auto p = [](int a) { return (a + a / 4 - a / 100 + a / 400) % 7; }; return 52 + ((p(yy) == 4 || p(yy - 1) == 3) ? 1 : 0); };
    if (w < 1) return weeks(y - 1); if (w > weeks(y)) return 1; return w;
}
static ws Fmt1(const wchar_t* f, const SYSTEMTIME& st) { wchar_t b[96]; GetDateFormatEx(LOCALE_NAME_USER_DEFAULT, 0, &st, f, b, 96, nullptr); return b; }

// m:ss.mmm (h:mm:ss.mmm), cut off, never rounded up: 59.999 s is 0:59.999.
static ws TimeText(int64_t ms) { return DurationText(ms) + Fmt(L".%03d", (int)(ms % 1000)); }
// The running time. Every digit sits in a cell as wide as the widest digit, so nothing moves sideways; the milliseconds are smaller.
struct TimeLabel : Label {
    Font part = FDisp(20, 600); float digit[2] = {};
    TimeLabel() : Label(L"", FDisp(34, 600)) { for (wchar_t c = L'0'; c <= L'9'; c++) { digit[0] = std::max(digit[0], MeasureText(ws(1, c), font).w); digit[1] = std::max(digit[1], MeasureText(ws(1, c), part).w); } }
    float Cell(wchar_t c, bool tail) const { return c >= L'0' && c <= L'9' ? digit[tail] : MeasureText(ws(1, c), tail ? part : font).w; }
    float Width() const { float w = 0; bool tail = false; for (wchar_t c : text) { tail |= c == L'.'; w += Cell(c, tail); } return w; }
    void Set(const ws& s) {
        if (s == text) return;
        bool same = s.size() == text.size(); text = s;   // same length = same place for every character: only this is drawn again
        if (!same) Relayout(); else if (!wnd || !wnd->PaintPart(this)) Invalidate();
    }
    Sz MeasureContent(Sz avail) override { return {std::min(Width(), avail.w), MeasureText(L"0", font).h}; }
    void PaintContent(Gfx& g) override {
        float w = Width(), k = w > rc.w() && w > 0 ? rc.w() / w : 1, x = rc.l; bool tail = false;   // hours: a little smaller, so it still fits
        for (wchar_t c : text) {
            tail |= c == L'.'; Font f = tail ? part : font; float cw = Cell(c, tail) * k; f.size *= k;
            float lift = tail ? 0.25f * (font.size - part.size) * k : 0;   // the two sizes stand on one line
            g.Text(ws(1, c), {x - 1, rc.t, x + cw + 1, rc.b - lift}, f, col, TA::Center, Al::End); x += cw;
        }
    }
};
// GUID_CONSOLE_DISPLAY_STATE (0 = the screen is off)
static const GUID kScreenState = {0x6FE69556, 0x704A, 0x47A0, {0x8F, 0x24, 0xC2, 0x8D, 0x93, 0x6F, 0xDA, 0x47}};

struct ClockPanel : Flyout {
    View* body = nullptr; View *tabTimer = nullptr, *tabWatch = nullptr; TimeLabel* big = nullptr; Label* ends = nullptr; TextBox* typed = nullptr; bool watch = false; ws shape;
    char ticking = 0; bool screenOff = false, locked = false; HPOWERNOTIFY screenNote = nullptr;
    Label *time, *secs, *ampm, *date, *month; View* grid; int vy, vm; UINT_PTR tick = 0; int lastDay = 0; bool h12 = false;
    ClockPanel() : Flyout(Panel::Clock, 360, true) {
        retain = true;   // the running time is redrawn by itself (PaintPart)
        DWORD it = 0; GetLocaleInfoEx(LOCALE_NAME_USER_DEFAULT, LOCALE_ITIME | LOCALE_RETURN_NUMBER, (LPWSTR)&it, 2); h12 = it == 0;
        auto* top = MkBox(root, Lay::H); top->margin = Thick(22, 16, 12, 14);
        auto* left = MkBox(top, Lay::V); left->star = 1;
        auto* row = MkBox(left, Lay::H); row->ha = Al::Start;
        time = MkLabel(row, L"", FDisp(40, 600)); secs = MkLabel(row, L"", FDisp(22), Col(K::Accent)); secs->margin = Thick(4, 0, 0, 7); secs->va = Al::End;
        ampm = MkLabel(row, L"", FText(15), Col(K::White, K::Dim)); ampm->margin = Thick(8, 0, 0, 9); ampm->va = Al::End;
        date = MkLabel(left, L"", FText(13), Col(K::White, K::Dim));
        auto* bell = IconBtn(top, 0xEA8F, 36, 15, [] { if (S.notifCentre) { ClosePanels(); TogglePanel(Panel::Notif, nullptr); } else Launch(L"ms-actioncenter:"); }); bell->va = Al::Start; bell->ha = Al::End;
        Divider(root);
        auto* nav = MkBox(root, Lay::H); nav->margin = Thick(20, 10, 12, 0); nav->gap = 2;
        month = MkLabel(nav, L"", FText(13, 600)); month->star = 1; month->va = Al::Center; month->hit = true;
        month->onClick = [this] { SYSTEMTIME n; GetLocalTime(&n); vy = n.wYear; vm = n.wMonth; Rebuild(); };
        auto step = [this](int d) { vm += d; if (vm < 1) { vm = 12; vy--; } if (vm > 12) { vm = 1; vy++; } Rebuild(); };
        IconBtn(nav, 0xE70E, 32, 12, [step] { step(-1); })->bg = Brush{}; IconBtn(nav, 0xE70D, 32, 12, [step] { step(1); })->bg = Brush{};
        grid = MkBox(root, Lay::Uniform); grid->cols = 7; grid->margin = Thick(14, 6, 14, 14); grid->cellH = 40;
        BuildTimer();
        SYSTEMTIME n; GetLocalTime(&n); vy = n.wYear; vm = n.wMonth; Rebuild(); Update();
    }
    // Timer and stopwatch. The body has one height in every state, so the panel never resizes under the pointer.
    void BuildTimer() {
        Divider(root);
        auto* box = MkBox(root, Lay::V); box->margin = Thick(20, 10, 20, 14); box->gap = 10;
        auto* tabs = MkBox(box, Lay::Uniform); tabs->cols = 2; tabs->gap = 6; tabs->cellH = 30;
        auto tab = [&](const wchar_t* text, bool isWatch) {
            auto* b = MkBox(tabs); b->radius = 15; b->hit = true; b->accName = text; b->onClick = [this, isWatch] { watch = isWatch; ShowTimer(); };
            auto* l = MkLabel(b, text, FText(12.5f, 600)); l->ha = l->va = Al::Center; return b;
        };
        tabTimer = tab(L"Timer", false); tabWatch = tab(L"Stopwatch", true);
        body = MkBox(box, Lay::V); body->fh = 76; body->gap = 8;
        { Timers& t = TimersState(); watch = !t.end && !t.left && t.swStart; }   // the tab with something going on
        ShowTimer();
    }
    void ShowTimer() {
        Timers& t = TimersState(); bool timer = !watch && (t.end || t.left);
        tabTimer->bg = SolidB(K::White, watch ? 0 : 0x26); tabWatch->bg = SolidB(K::White, watch ? 0x26 : 0); tabTimer->bgHover = tabWatch->bgHover = SolidB(K::White, 0x30);
        ws now = watch ? Fmt(L"w%d%d", t.swStart != 0, t.swSum != 0) : timer ? Fmt(L"r%d", t.end != 0) : ws(L"idle");
        if (now != shape) {   // other buttons: built again
            bool inside = false; for (View* v = focus; v; v = v->parent) inside |= v == body;   // the focus is on a button that goes away
            shape = now; if (inside) SetFocus(nullptr); body->Clear(); big = nullptr; ends = nullptr; typed = nullptr;
            if (watch || timer) {
                auto* row = MkBox(body, Lay::H); row->gap = 8; row->fh = 76;
                auto* tx = MkBox(row, Lay::V); tx->star = 1; tx->va = Al::Center;
                big = tx->Add(new TimeLabel()); ends = MkLabel(tx, L"", FText(12), Col(K::White, K::Dim));
                auto act = [&](const wchar_t* text, bool accent, std::function<void(Timers&)> fn) {
                    auto* p = Pill(row, text, 0, accent, [this, fn] { UiOnce(0, [this, fn] { fn(TimersState()); TimersChanged(); ShowTimer(); }); }); p->va = Al::Center;
                };
                if (watch) {
                    act(t.swStart ? L"Pause" : t.swSum ? L"Resume" : L"Start", true, [](Timers& s) { s.SwToggle(UnixMs()); });
                    act(L"Reset", false, [](Timers& s) { s.SwReset(); });
                } else {
                    act(t.end ? L"Pause" : L"Resume", true, [](Timers& s) { if (s.end) s.Pause(UnixMs()); else s.Resume(UnixMs()); });
                    act(L"Reset", false, [](Timers& s) { s.Reset(); });
                }
            } else {
                auto* chips = MkBox(body, Lay::Uniform); chips->cols = 6; chips->gap = 6; chips->cellH = 32;
                for (auto [m, name] : {std::pair{1, L"1 min"}, {5, L"5 min"}, {10, L"10 min"}, {15, L"15 min"}, {30, L"30 min"}, {60, L"1 hour"}}) {
                    auto* c = MkBox(chips); c->radius = 10; c->hit = true; c->bg = SolidB(K::White, K::Card); c->bgHover = SolidB(K::White, K::CardHover); c->accName = ws(L"Start a timer of ") + name;
                    c->onClick = [this, m] { UiOnce(0, [this, m] { StartTimer(m * 60000LL); }); };
                    auto* l = MkLabel(c, name, FText(12)); l->ha = l->va = Al::Center;
                }
                auto* row = MkBox(body, Lay::H); row->gap = 8; row->fh = 36;
                auto* f = MkBox(row); f->star = 1; f->radius = 8; f->pad = Thick(12, 0); f->bg = SolidB(K::Black, 0x40);
                typed = f->Add(new TextBox()); typed->placeholder = L"Minutes, or 1:30:00"; typed->accName = L"Timer length"; typed->font = FText(13);
                auto go = [this] { if (typed) if (int64_t ms = ParseDuration(typed->text)) UiOnce(0, [this, ms] { StartTimer(ms); }); };
                typed->onEnter = go;
                Pill(row, L"Start", 0, true, go)->va = Al::Center;
            }
            if (inside && kbCue) SetFocus(FirstButton(body));   // by keyboard: on to the button now in that place, not back to the start of the panel
            Relayout();
        }
        TimerText(); Frames();
    }
    // The milliseconds move at every screen refresh, and only while they are on show: panel open, this tab counting, screen on, not locked.
    bool Counting() { Timers& t = TimersState(); return shown && big && !screenOff && !locked && (watch ? t.swStart : t.end) != 0; }
    void Frames() {
        bool want = Counting(); if (want == AnimActive(&ticking)) return;
        if (want) AnimEvery(&ticking, [this] { TimerText(); Frames(); }); else AnimCancel(&ticking);
    }
    void OnShown() override { Frames(); }
    LRESULT Proc(UINT m, WPARAM w, LPARAM l) override {
        if (m == WM_POWERBROADCAST && w == PBT_POWERSETTINGCHANGE && l) {
            auto* s = (const POWERBROADCAST_SETTING*)l; if (s->PowerSetting == kScreenState) { screenOff = s->Data[0] == 0; Frames(); }
            return TRUE;
        }
        if (m == WM_WTSSESSION_CHANGE && (w == WTS_SESSION_LOCK || w == WTS_SESSION_UNLOCK)) { locked = w == WTS_SESSION_LOCK; Frames(); }
        return Flyout::Proc(m, w, l);
    }
    static View* FirstButton(View* v) { if (v->Clickable()) return v; for (auto* k : v->kids) if (auto* r = FirstButton(k)) return r; return nullptr; }
    void StartTimer(int64_t ms) { TimersState().Start(ms, UnixMs()); TimersChanged(); ShowTimer(); }
    void TimerText() {
        if (!big || ((screenOff || locked) && !big->text.empty())) return;   // nothing to see: the 200 ms look repaints nothing either
        Timers& t = TimersState(); int64_t now = UnixMs();
        big->Set(TimeText(watch ? t.SwElapsed(now) : t.Left(now)));   // 0:00.000 only when it has ended
        ends->Set(watch ? ws() : t.end ? L"Ends " + TimeOfDay(t.end) : ws(L"Paused"));
        ends->Show(!watch);
    }
    void Update() {
        SYSTEMTIME st; GetLocalTime(&st);
        int h = st.wHour; ws ap; if (h12) { ap = h >= 12 ? L"PM" : L"AM"; h = h % 12; if (!h) h = 12; }
        time->Set(h12 ? Fmt(L"%d:%02d", h, st.wMinute) : Fmt(L"%02d:%02d", h, st.wMinute)); secs->Set(Fmt(L":%02d", st.wSecond)); ampm->Set(ap); ampm->visible = h12;
        date->Set(Fmt1(L"dddd, d MMMM yyyy", st) + L"  ·  Week " + std::to_wstring(IsoWeek(st.wYear, st.wMonth, st.wDay)));
        if (st.wDay != lastDay) { lastDay = st.wDay; Rebuild(); }
        if (body) ShowTimer();   // the time left, and a timer that ended while the panel was open
    }
    void Rebuild() {
        grid->Clear(); SYSTEMTIME first{}; first.wYear = (WORD)vy; first.wMonth = (WORD)vm; first.wDay = 1;
        month->Set(Fmt1(L"MMMM yyyy", first));
        DWORD fdw = 0; GetLocaleInfoEx(LOCALE_NAME_USER_DEFAULT, LOCALE_IFIRSTDAYOFWEEK | LOCALE_RETURN_NUMBER, (LPWSTR)&fdw, 2);   // 0 = Monday
        for (int c = 0; c < 7; c++) {
            wchar_t b[16] = {}; GetLocaleInfoEx(LOCALE_NAME_USER_DEFAULT, LOCALE_SSHORTESTDAYNAME1 + (fdw + c) % 7, b, 16);
            auto* l = MkLabel(grid, b, FText(12), Col(K::White, K::Dim)); l->ta = TA::Center; l->margin = Thick(4, 0, 4, 0); l->tva = Al::Center;
        }
        FILETIME ft; SystemTimeToFileTime(&first, &ft); SYSTEMTIME fs; FileTimeToSystemTime(&ft, &fs);
        int off = ((fs.wDayOfWeek + 6) % 7 - (int)fdw + 7) % 7;
        ULARGE_INTEGER u; u.LowPart = ft.dwLowDateTime; u.HighPart = ft.dwHighDateTime; u.QuadPart -= (ULONGLONG)off * 864000000000ULL;
        SYSTEMTIME now; GetLocalTime(&now);
        for (int i = 0; i < 42; i++) {
            FILETIME f; f.dwLowDateTime = u.LowPart; f.dwHighDateTime = u.HighPart; SYSTEMTIME d; FileTimeToSystemTime(&f, &d); u.QuadPart += 864000000000ULL;
            bool today = d.wYear == now.wYear && d.wMonth == now.wMonth && d.wDay == now.wDay, inMonth = d.wMonth == vm;
            auto* cell = MkBox(grid); auto* c = MkBox(cell); c->fw = c->fh = 38; c->radius = 19; c->margin = Thick(1); c->va = c->ha = Al::Center; c->hit = true;
            if (today) c->bg = SolidB(K::Accent); c->bgHover = today ? SolidB(K::Accent) : SolidB(K::White, 0x26);
            auto* l = MkLabel(c, std::to_wstring(d.wDay), FText(12.5f, today ? 600 : 400), today ? Col(K::Black) : Col(K::White, inMonth ? 255 : K::Faint)); l->ta = TA::Center; l->tva = Al::Center;
        }
        Relayout();
    }
    void OnOpen() override {   // the panel is kept between openings: back to this month before it shows
        SYSTEMTIME n; GetLocalTime(&n); if (vy != n.wYear || vm != n.wMonth) { vy = n.wYear; vm = n.wMonth; Rebuild(); }
        screenOff = locked = false; screenNote = RegisterPowerSettingNotification(hwnd, &kScreenState, DEVICE_NOTIFY_WINDOW_HANDLE); WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION);   // answers at once with the screen's state
        Update(); tick = UiTimer(200, [this] { Update(); }); }
    void OnClose() override {
        AnimCancel(&ticking); if (tick) { UiKillTimer(tick); tick = 0; }
        if (screenNote) { UnregisterPowerSettingNotification(screenNote); screenNote = nullptr; } WTSUnRegisterSessionNotification(hwnd);
    }
};
Flyout* MakeClockPanel() { return new ClockPanel(); }

bool ClockSelfTest(ws& detail) {
    ws bad; auto expect = [&](bool ok, const wchar_t* what) { if (!ok && bad.empty()) bad = what; };
    Timers keep = TimersState(); TimersState() = {};
    std::unique_ptr<ClockPanel> p(new ClockPanel());
    auto height = [&] { return p->root->Measure({p->widthDip, 1e5f}).h; };
    auto named = [&] { bool ok = true; std::function<void(View*)> walk = [&](View* v) { if (v->visible && v->Clickable() && AccNameOf(v).empty()) ok = false; for (auto* k : v->kids) walk(k); }; walk(p->root); return ok; };
    float idle = height(); expect(idle > 400 && idle <= 648, L"fits a 1080p screen at 150%"); expect(named(), L"a button without a name");
    TimersState().Start(90000, UnixMs()); p->ShowTimer(); expect(p->big && p->big->text.size() == 8 && p->big->text.starts_with(L"1:") && height() == idle && named(), L"running timer");
    TimersState().Pause(UnixMs()); p->ShowTimer(); expect(p->big && height() == idle, L"paused timer");
    expect(TimeText(0) == L"0:00.000" && TimeText(59999) == L"0:59.999" && TimeText(60000) == L"1:00.000" && TimeText(3599999) == L"59:59.999" && TimeText(3600000) == L"1:00:00.000", L"milliseconds at the edges");
    { TimersState() = {}; TimersState().left = 61001; p->ShowTimer(); float w = p->big->Width(); expect(p->big->text == L"1:01.001", L"paused value"); TimersState().left = 8888; p->ShowTimer(); TimersState().left = 1111; p->ShowTimer(); float one = p->big->Width(); TimersState().left = 8888; p->ShowTimer(); expect(one == p->big->Width() && w == one, L"digits keep their place"); TimersState().left = 90000; }
    TimersState().Reset(); p->ShowTimer(); expect(p->typed && !p->big, L"reset goes back to the choices");
    p->watch = true; p->ShowTimer(); expect(p->big && p->big->text == L"0:00.000" && height() == idle && named(), L"stopwatch");
    p->kbCue = true; p->SetFocus(p->tabTimer); p->tabTimer->onClick(); expect(p->focus == p->tabTimer, L"keyboard focus stays on the tab");
    p->SetFocus(p->FirstButton(p->body)); TimersState().Start(90000, UnixMs()); p->ShowTimer(); expect(p->focus && p->focus == p->FirstButton(p->body), L"keyboard focus stays in the timer's buttons");
    TimersState() = keep; detail = bad.empty() ? Fmt(L"%d high in every state", (int)idle) : bad; return bad.empty();
}
