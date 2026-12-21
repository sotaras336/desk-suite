#include "pch.h"
#include "bar.h"
#include "flyout.h"
#include "quick.h"
#include "widgets.h"
#include "dmstyle.h"

// The DeskBar settings window, in DeskMode's look: a rail of four pages on the left, each page a few cards of switches.
// Everything applies the moment it changes; there is no OK button.
namespace {
using dm::Raw; using dm::Fill;
const uint32_t kSoft = 0x7FD3FF;

struct SettingsWnd : Wnd { SettingsWnd() { noActivate = false; } };
std::unique_ptr<SettingsWnd> g_sw;
Scroll* g_scroll = nullptr; std::vector<View*> g_nav; int g_cur = 0;
TextBox* g_find = nullptr; ws g_query, g_hl; View* g_hlView = nullptr; int g_last = 0, g_gen = 0;   // search box, what it holds, the row to flash after a jump, the page behind the results
View *g_railUpd = nullptr, *g_pageUpd = nullptr; Label* g_updStatus = nullptr;   // the Update now buttons (rail: every page) and the Updates page's status line

ImgP IconRes(int id, int px) {   // the exe's own icons: 1 DeskBar, 2 DeskMode
    static std::map<int, ImgP> c; auto& m = c[id * 1000 + px];
    if (!m) if (HICON h = (HICON)LoadImageW(GetModuleHandleW(nullptr), MAKEINTRESOURCEW(id), IMAGE_ICON, px, px, 0)) { m = ImgFromHIcon(h, px); if (id == 2) m = ImgForTheme(m); DestroyIcon(h); }
    return m;
}
Pic* MkPic(View* parent, ImgP img, float sz) { auto* p = parent->Add(new Pic()); p->fw = p->fh = sz; p->img = img; p->va = Al::Center; return p; }
Label* Dim(View* parent, const ws& t, float sz = 13.5f) { auto* l = MkLabel(parent, t, FText(sz), Col(K::White, 0x9C)); l->wrap = true; return l; }

// a card of rows; rows are separated by a hairline that starts after the icon
View* Card(View* parent, const ws& title = L"") {
    if (!title.empty()) dm::Title(parent, title)->margin = Thick(4, 18, 0, 10);
    auto* c = dm::Card(parent); c->pad = Thick(8); c->margin = Thick(0, 0, 0, 6); return c;
}
void Sep(View* card) { if (card->kids.empty()) return; auto* d = MkBox(card); d->fh = 1; d->bg = Fill(0x0E); d->margin = Thick(64, 0, 10, 0); }
View* RowBase(View* card, wchar_t glyph, ImgP img, const ws& title, const ws& desc) {
    Sep(card);
    auto* r = MkBox(card, Lay::H); r->gap = 14; if (!g_hl.empty() && title == g_hl && !g_hlView) { g_hlView = r; r->bg = Fill(0x24); }   // a search jump lands here
    r->pad = Thick(12, 14, 14, 14); r->radius = 10;
    auto* disc = MkBox(r, Lay::Overlay); disc->fw = disc->fh = 38; disc->radius = 10; disc->bg = Fill(0x10); disc->va = Al::Center;
    if (img) { auto* p = MkPic(disc, img, 18); p->ha = Al::Center; } else { auto* g = MkGlyph(disc, glyph, 18, Raw(kSoft)); g->ha = g->va = Al::Center; }
    auto* tx = MkBox(r, Lay::V); tx->star = 1; tx->va = Al::Center; tx->gap = 2;
    MkLabel(tx, title, FText(15)); if (!desc.empty()) Dim(tx, desc);
    return r;
}
// a switch row: a tap anywhere on the row flips it
Toggle* Row(View* card, wchar_t glyph, const ws& title, const ws& desc, bool v, std::function<void(bool)> f, ImgP img = nullptr) {
    auto* r = RowBase(card, glyph, img, title, desc); r->hit = true; r->bgHover = Fill(0x08);
    auto* t = r->Add(new Toggle()); t->va = Al::Center; t->Set(v);
    auto fn = [f](bool on) { f(on); SaveSettingsSoon(); };
    t->onChange = fn; r->onClick = [t, fn] { t->Set(!t->on); fn(t->on); };
    return t;
}
// a row that opens something (a chevron instead of a switch)
View* LinkRow(View* card, wchar_t glyph, const ws& title, const ws& desc, std::function<void()> fn, ImgP img = nullptr) {
    auto* r = RowBase(card, glyph, img, title, desc); r->hit = true; r->bgHover = Fill(0x08); r->onClick = std::move(fn);
    auto* g = MkGlyph(r, 0xE76C, 12, Col(K::White, 0x90)); g->va = Al::Center; g->margin = Thick(0, 0, 6, 0);
    return r;
}
View* Btn(View* parent, const ws& text, wchar_t glyph, bool primary, std::function<void()> fn) {
    auto* b = MkBox(parent, Lay::H); b->hit = true; b->radius = 10; b->pad = Thick(16, 9); b->gap = 8; b->onClick = std::move(fn);
    if (primary) { b->bg = dm::Glow(); b->bgHover = dm::Glow(); b->opacity = 1; } else { b->bg = Fill(0x10); b->bgHover = Fill(0x1C); b->borderW = 1; b->border = Raw(0xFFFFFF, 0x14); }
    if (glyph) { auto* g = MkGlyph(b, glyph, 13); g->va = Al::Center; }
    auto* l = MkLabel(b, text, FText(13.5f, primary ? 600 : 400)); l->va = Al::Center; return b;
}
View* Keys(View* parent, std::initializer_list<const wchar_t*> keys) {   // Ctrl + Alt + D, drawn as keycaps
    auto* k = MkBox(parent, Lay::H); k->gap = 4; k->va = Al::Center;
    for (auto* s : keys) { auto* c = MkBox(k); c->radius = 6; c->pad = Thick(8, 3, 8, 4); c->bg = Fill(0x12); c->borderW = 1; c->border = Raw(0xFFFFFF, 0x1C); MkLabel(c, s, FText(12, 600)); }
    return k;
}
// page header: a gradient tile, the page name, one line on what is here
View* Head(View* col, wchar_t glyph, ImgP img, const ws& title, const ws& sub) {
    auto* h = MkBox(col, Lay::H); h->gap = 16; h->margin = Thick(0, 0, 0, 12);
    auto* tile = MkBox(h, Lay::Overlay); tile->fw = tile->fh = 56; tile->radius = 14; tile->bg = dm::Glow(); tile->va = Al::Center;
    if (img) { auto* p = MkPic(tile, img, 26); p->ha = Al::Center; } else { auto* g = MkGlyph(tile, glyph, 22, Raw(0xFFFFFF)); g->ha = g->va = Al::Center; }
    auto* tx = MkBox(h, Lay::V); tx->star = 1; tx->va = Al::Center; tx->gap = 3;
    MkLabel(tx, title, FDisp(28, 600)); Dim(tx, sub, 13);
    return h;
}

void Show(int page);
// the bottom of a page: puts that page's switches back to how DeskBar ships
void ResetRow(View* col, int page, std::function<void()> fn) {
    auto* b = MkBox(col, Lay::H); b->margin = Thick(0, 10, 0, 0); b->gap = 12;
    Btn(b, L"Put this page back to normal", 0xE777, false, [page, fn] { fn(); SaveSettingsSoon(); UiPost([page] { Show(page); }); })->va = Al::Center;
    auto* d = Dim(b, L"Only the switches on this page.", 12); d->va = Al::Center;
}

enum { kPgTaskbar, kPgScreens, kPgDeskMode, kPgColours, kPgDrawer, kPgTune, kPgApps, kPgStartup, kPgHelp, kPgSearch };   // the order of kPages below
void PageTaskbar(View* col) {
    Head(col, 0xE90C, nullptr, L"Taskbar", L"What the bar shows and what the Windows key does.");
    auto* c = Card(col, L"Start");
    Row(c, 0xE71D, L"Windows key opens DeskBar's Start", L"Off: the Windows key opens Windows' own Start.", S.winKeyOpensStart, [](bool v) { S.winKeyOpensStart = v; });
    c = Card(col, L"On the bar");
    Row(c, 0xE83F, L"Battery percentage", L"Next to the battery icon.", S.showBatteryPercent, [](bool v) { S.showBatteryPercent = v; });
    Row(c, 0xE7C4, L"Task view button", L"Next to Start; opens Windows' Task view.", S.taskViewButton, [](bool v) { S.taskViewButton = v; for (auto* b : AllBars()) if (b->taskBtn) b->taskBtn->Show(v); });
    Row(c, 0xE768, L"Media player", L"Song, artist and play controls while something plays.", S.showMedia, [](bool v) { S.showMedia = v; });
    Row(c, 0, L"DeskMode button", L"Next to the keyboard language; opens DeskMode.", S.dmButton, [](bool v) { S.dmButton = v; for (auto* b : AllBars()) if (b->dmBtn) b->dmBtn->Show(v); }, IconRes(2, 32));
    for (int i = 0; i < kWidgetCount; i++) { ws id = kWidgets[i].id; Row(c, 0xE721, L"Search box", id == L"search" ? ws(L"Next to the Windows key. Type, press Enter: searches Google.") : ws(kWidgets[i].name), HasWidget(id), [id](bool v) { SetWidget(id, v); }); }
    c = Card(col, L"Notifications");
    Row(c, 0xEA8F, L"Notifications centre", L"The bell and Windows key + N open DeskBar's own list. Off: Windows' own.", S.notifCentre, [](bool v) { S.notifCentre = v; for (auto* b : AllBars()) if (b->bellBtn) b->bellBtn->Show(v && S.notifBell); });
    Row(c, 0xEA8F, L"Bell on the bar", L"Optional. Off: open notifications with Windows key + N or the bell in the calendar.", S.notifBell, [](bool v) { S.notifBell = v; for (auto* b : AllBars()) if (b->bellBtn) b->bellBtn->Show(S.notifCentre && v); });
    c = Card(col, L"Clipboard");
    Row(c, 0xE77F, L"Clipboard history", L"Remembers the last 25 things you copied until you sign out. Copies from password managers are never kept.", S.clipHistory, [](bool v) { ClipSetOn(v); });
    Row(c, 0xE765, L"Windows key + V opens it", L"Off: Windows key + V opens Windows' own clipboard.", S.clipWinV, [](bool v) { S.clipWinV = v; });
    Sep(c);
    { auto* r = MkBox(c, Lay::H); r->pad = Thick(12, 10); r->gap = 10;
      auto* d = Dim(r, L"Pinned snippets are saved on this PC, locked to your Windows account.", 13); d->star = 1; d->va = Al::Center;
      Btn(r, L"Open", 0xE77F, false, [] { if (Bar* b = BarHere()) OpenClipboardPanel(b); })->va = Al::Center;
      Btn(r, L"Clear history", 0xE74D, false, [] { ClipClearHistory(); })->va = Al::Center; }
    c = Card(col, L"Effects");
    Row(c, 0xE71E, L"Magnify apps under the mouse", L"The icon you point at grows smoothly, the others stay put.", S.hoverMagnify, [](bool v) { S.hoverMagnify = v; for (auto* b : AllBars()) for (auto* t : b->btns) t->Invalidate(); });
    ResetRow(col, kPgTaskbar, [] { S.taskViewButton = false; for (auto* b : AllBars()) if (b->taskBtn) b->taskBtn->Show(false); S.winKeyOpensStart = true; S.showBatteryPercent = true; S.showMedia = true; S.hoverMagnify = false; S.clipWinV = true; ClipSetOn(true);
        S.dmButton = true; for (auto* b : AllBars()) { if (b->dmBtn) b->dmBtn->Show(true); for (auto* t : b->btns) t->Invalidate(); } });
}

void Show(int page);
void PageScreens(View* col) {
    Head(col, 0xE7F4, nullptr, L"Screens and windows", L"How the mouse and windows move between your screens.");
    auto* c = Card(col, L"The mouse");
    Row(c, 0xE962, L"Same place on the next screen", L"Crossing to a screen of another size, the mouse keeps its height.", S.mouseBridge, [](bool v) { S.mouseBridge = v; });
    {   // edge resistance: a segmented strip under its row
        auto* r = RowBase(c, 0xE7F7, nullptr, L"Edge resistance", L"How hard you push past a screen's edge before the mouse crosses.");
        (void)r; auto* sw = MkBox(c, Lay::V); sw->margin = Thick(64, 0, 12, 10);
        dm::Strip(sw, {L"None", L"Light", L"Medium", L"Strong"}, std::clamp(S.edgeResistance, 0, 3), 4, [](int i) { S.edgeResistance = i; SaveSettingsSoon(); UiPost([] { Show(kPgScreens); }); });
    }
    c = Card(col, L"Windows");
    Row(c, 0xE740, L"Snap onto one screen", L"A window dropped across two screens moves onto the one holding most of it.", S.snapOnRelease, [](bool v) { S.snapOnRelease = v; });
    Row(c, 0xE73F, L"Keep the size in proportion", L"A window dragged to a bigger or smaller screen resizes with it.", S.keepSizeRatio, [](bool v) { S.keepSizeRatio = v; });
    Row(c, 0xE777, L"Rescue windows", L"Windows on an unplugged screen move to one you can see.", S.rescueWindows, [](bool v) { S.rescueWindows = v; });
    Row(c, 0xE8A7, L"Popups follow their window", L"Dialogs open on the same screen as their program.", S.popupsFollowOwner, [](bool v) { S.popupsFollowOwner = v; });
    ResetRow(col, kPgScreens, [] { S.mouseBridge = true; S.edgeResistance = 2; S.snapOnRelease = true; S.keepSizeRatio = true; S.rescueWindows = true; S.popupsFollowOwner = true; });
}

void PageDeskMode(View* col) {
    Head(col, 0, IconRes(2, 32), L"DeskMode", L"Refresh rate, power mode and brightness for every screen.");
    {   // the hero: open it
        auto* h = MkBox(col, Lay::H); h->radius = 16; h->pad = Thick(18, 16); h->gap = 16; h->margin = Thick(0, 0, 0, 6); h->bg = dm::Glow();
        auto* tx = MkBox(h, Lay::V); tx->star = 1; tx->va = Al::Center; tx->gap = 3;
        MkLabel(tx, L"Go max, Go easy, or pick each screen's rate", FText(15, 600));
        auto* s = MkLabel(tx, L"Opens from the DeskMode button on the taskbar, or Ctrl+Alt+D.", FText(12.5f), Raw(0xFFFFFF, 0xC8)); s->wrap = true;
        auto* b = MkBox(h, Lay::H); b->hit = true; b->radius = 10; b->pad = Thick(16, 9); b->va = Al::Center; b->bg = SolidC(Raw(0xFFFFFF, 0xF0)); b->bgHover = SolidC(Raw(0xFFFFFF));
        MkLabel(b, L"Open DeskMode", FText(13.5f, 600), Raw(0x0B3A66)); b->onClick = [] { if (Bar* bb = BarHere()) OpenDeskModePanel(bb); };
    }
    auto* c = Card(col, L"By itself");
    Row(c, 0xE945, L"Go max when docked", L"Monitor and charger connected: every screen at its top rate, Best performance.", S.dmAutoMax, [](bool v) { S.dmAutoMax = v; });
    Row(c, 0xE7A7, L"Undo when undocked", L"Monitor or charger unplugged: screens and power mode go back.", S.dmRestore, [](bool v) { S.dmRestore = v; });
    Row(c, 0xE740, L"F11 goes borderless in games", L"Minecraft and other GLFW games go borderless: no blink on the monitor.", S.dmF11Borderless, [](bool v) { S.dmF11Borderless = v; });
    Row(c, 0xE7FC, L"Hands off during games", L"Nothing changes by itself while a full-screen game is up.", S.dmGameLock, [](bool v) { S.dmGameLock = v; });
    c = Card(col, L"Presets");
    LinkRow(c, 0xE713, L"Choose what Go max and Go easy do", L"The rate for each screen, the power mode, Energy saver.", [] {
        Bar* bb = BarHere(); if (!bb) return; OpenDeskModePanel(bb); if (auto* q = (QuickPanel*)Panel_(Panel::Quick)) if (q->shown) q->ShowDetail(MakeDeskModeSettings(q), true); });
    c = Card(col, L"Shortcuts");
    auto key = [&](const ws& what, const wchar_t* k) { Sep(c); auto* r = MkBox(c, Lay::H); r->pad = Thick(12, 9); auto* l = MkLabel(r, what, FText(13.5f)); l->star = 1; l->va = Al::Center; Keys(r, {L"Ctrl", L"Alt", k}); };
    key(L"Open DeskMode", L"D"); key(L"Go max", L"M"); key(L"Go easy", L"B"); key(L"Borderless full screen for the window in front", L"F");
    ResetRow(col, kPgDeskMode, [] { S.dmAutoMax = true; S.dmRestore = true; S.dmF11Borderless = true; S.dmGameLock = true; });
}

void PageStartup(View* col) {
    Head(col, 0xE7E8, nullptr, L"Start-up and updates", L"Starting with Windows, updates, and backing up your settings.");
    auto* c = Card(col, L"Starting up");
    auto* sign = Row(c, 0xE7E8, L"Start DeskBar when I sign in", L"Runs as a scheduled task, so it starts before the desktop shows.", true, [](bool on) { std::thread([on] { SetSignInTask(on); }).detach(); });
    static int signGen = 0; int gen = ++signGen;   // the page can be rebuilt (and this switch deleted) while PowerShell answers: only the newest build may be touched
    std::thread([sign, gen] { ws s = SignInTaskState(); bool on = s == L"?" || (!s.empty() && !ContainsI(s, L"Disabled"));
        UiPost([sign, on, gen] { if (gen == signGen && g_sw && g_sw->hwnd && g_cur == kPgStartup) { sign->Set(on); sign->Invalidate(); } }); }).detach();
    c = Card(col, L"Updates");
    Row(c, 0xE895, L"Look for updates once a day", L"Only looks. Nothing installs until you press Update.", S.updateCheck, [](bool v) { S.updateCheck = v; });
    Sep(c);
    auto* st = MkBox(c, Lay::H); st->pad = Thick(12, 10); st->gap = 10;
    auto* us = Dim(st, UpdateStatus().empty() ? ws(L"Not checked yet.") : UpdateStatus(), 13); us->star = 1; us->va = Al::Center;
    Btn(st, L"Check now", 0xE72C, false, [] { UpdateCheck(); })->va = Al::Center;
    g_pageUpd = Btn(st, L"Update now", 0xE896, true, [] { UpdateNow(); }); g_pageUpd->va = Al::Center; g_pageUpd->visible = UpdateNewer();
    g_updStatus = us;
    c = Card(col, L"Your settings");
    auto* sx = MkBox(c, Lay::H); sx->pad = Thick(12, 10); sx->gap = 10;
    auto* sm = Dim(sx, L"Everything you set in DeskBar, DeskDrawer and DeskTune, kept in Documents\\Desk settings: for a new PC or before a reinstall.", 13); sm->star = 1; sm->va = Al::Center; sm->wrap = true;
    Btn(sx, L"Save", 0xE74E, false, [sm] { sm->Set(DeskSettingsExport()); })->va = Al::Center;
    Btn(sx, L"Bring back", 0xE777, false, [sm] { sm->Set(DeskSettingsImport()); })->va = Al::Center;
    ResetRow(col, kPgStartup, [] { S.updateCheck = true; });
}

void PageApps(View* col) {
    Head(col, 0xE71D, nullptr, L"Desk apps", L"The whole Desk suite in one place: install, update and open each app.");
    auto* c = Card(col, L"One look");
    auto* t = Dim(c, L"The colour theme you pick in Quick settings, or in DeskDrawer's View menu, is worn by all three apps.", 13); t->margin = Thick(12, 10, 12, 10);
    c = Card(col, L"Apps");
    auto ver = [](const ws& stamp) { ws d = UpdateDay(stamp); return d.empty() ? ws() : L"Version of " + d + L" · "; };
    {   // DeskBar itself: running (this window is DeskBar), so no Open; its own self-update (update.cpp)
        auto* r = RowBase(c, 0xE90C, nullptr, L"DeskBar", L"The taskbar, Start, search and Quick settings.");
        if (UpdateNewer() && !UpdateBusy()) Btn(r, L"Update", 0xE896, true, [] { UpdateNow(); })->va = Al::Center;
        ws st = UpdateStatus(); auto* s = Dim(c, ver(UpdateSelfBuilt()) + (st.empty() ? ws(L"Running") : st), 12); s->margin = Thick(64, 0, 12, 10);
    }
    for (int i = 0; i < DeskAppCount(); i++) {
        ws name = DeskAppName(i), state = DeskAppState(name); bool have = FileExists(DeskAppExe(name));
        auto* r = RowBase(c, DeskAppGlyph(i), nullptr, name, DeskAppWhat(i));
        if (have) Btn(r, L"Open", 0xE8A7, false, [name] { Launch(DeskAppExe(name)); })->va = Al::Center;
        if (!have || ContainsI(state, L"new version")) Btn(r, have ? L"Update" : L"Install", have ? 0xE896 : 0xE896, true, [name] { DeskAppInstall(name); })->va = Al::Center;
        auto* s = Dim(c, (have ? ver(DeskAppBuilt(name)) : ws()) + (state.empty() ? ws(have ? L"Installed" : L"Not installed") : state), 12); s->margin = Thick(64, 0, 12, 10);
    }
    auto* b = MkBox(col, Lay::H); b->margin = Thick(0, 6, 0, 0); Btn(b, L"Look for updates", 0xE72C, false, [] { DeskAppsCheck(); UpdateCheck(); });
    if (DeskAppState(DeskAppName(0)).empty()) UiPost([] { DeskAppsCheck(); });   // first visit: look once
    if (UpdateStatus().empty()) UiPost([] { UpdateCheck(); });
}

// ---- Colours: one for the suite, or one per app (deskapps.cpp keeps them in %LOCALAPPDATA%\Desk)
D2D1_COLOR_F SwatchColour(const ThemeDef& t) {   // what a theme looks like, as one dot
    if (t.kind == 1) return Raw(0x1A1A1A); if (t.kind == 2) return Raw(0xF2F2F2); if (t.kind == 3) return Raw(0x9AA4B4, 0x90);
    return ColFor(t, 0x1167C4);
}
// The one colour editor (Quick settings > Colour): every app's colour while "Same colour for every app" is on, else the bar's or DeskMode's own (MakeThemePage).
// DeskDrawer and DeskTune open it too (code 5) when the colour is shared, so a colour is always edited in the same place.
void OpenColourEditor(bool dm) {
    Bar* b = BarHere(); auto* q = (QuickPanel*)Panel_(Panel::Quick); if (!b || !q) return;
    if (!q->shown || q->hiding) TogglePanel(Panel::Quick, b);
    if (q->shown && !q->hiding) q->ShowDetail(MakeThemePage(q, dm), dm && ThemesSeparate());
}
void Swatches(View* col, const ws& title, const ws& app) {
    auto* c = Card(col, title); ws cur = ThemeOf(app);
    auto* row = MkBox(c, Lay::Wrap); row->gap = 10; row->pad = Thick(10, 10, 10, 6);
    bool known = false;
    for (int i = 0; i < kThemeCount; i++) {
        const ThemeDef& t = kThemes[i]; ws id = t.id; bool on = cur == id || StartsI(cur, id + L":"); known |= on;
        auto* sw = MkBox(row, Lay::Overlay); sw->fw = sw->fh = 34; sw->radius = 17; sw->bg = SolidC(SwatchColour(t)); sw->hit = true; sw->tip = t.name;
        sw->borderW = on ? 3 : 1; sw->border = on ? Raw(0xFFFFFF) : Raw(0xFFFFFF, 0x30);
        sw->onClick = [app, id] { ThemeSet(app, id); UiPost([] { Show(kPgColours); }); };
    }
    ws name = known ? ws() : cur.empty() ? ws(L"the bar's colour") : StartsI(cur, L"custom") ? ws(L"a custom colour") : StartsI(cur, L"accent") ? ws(L"Windows' accent colour") : cur;
    bool ours = app.empty() || app == L"deskbar" || app == L"deskmode";   // DeskBar's editor; DeskDrawer and DeskTune have their own for their own colour
    if (ours) Btn(row, L"Any colour…", 0xE790, false, [app] { OpenColourEditor(app == L"deskmode"); })->va = Al::Center;
    ws more = ours ? ws() : L" Any colour and fades: " + ws(app == L"deskdrawer" ? L"DeskDrawer" : L"DeskTune") + L"'s own colour button.";
    auto* d = Dim(c, (known ? ws(L"Point at a dot for its name.") : L"Now: " + name + L".") + more, 12); d->margin = Thick(12, 0, 12, 10);
}
void PageColours(View* col) {
    Head(col, 0xE790, nullptr, L"Colours", L"One colour for the whole suite, or a different one for each app.");
    bool sep = ThemesSeparate();
    auto* c = Card(col, L"");
    Row(c, 0xE8B9, L"Same colour for every app", L"Off: DeskBar, DeskMode, DeskDrawer and DeskTune can each wear their own.", !sep, [](bool v) { ThemesSetSeparate(!v); UiPost([] { Show(kPgColours); }); });
    if (!sep) Swatches(col, L"Every app", L"");
    else { const wchar_t* ids[] = {L"deskbar", L"deskmode", L"deskdrawer", L"desktune"}, *names[] = {L"DeskBar", L"DeskMode", L"DeskDrawer", L"DeskTune"}; for (int i = 0; i < 4; i++) Swatches(col, names[i], ids[i]); }
    auto* n = Dim(col, L"DeskBar and DeskMode take a second to restart into a new colour; this window comes back.", 12); n->margin = Thick(4, 4, 4, 0);
}
// ---- DeskDrawer and DeskTune: their settings, applied by the apps themselves (deskapps.cpp)
bool NotInstalled(View* col, const ws& name) {
    if (FileExists(DeskAppExe(name))) return false;
    auto* c = Card(col, L""); auto* r = RowBase(c, 0xE896, nullptr, name + L" isn't installed", L"Install it from the newest Desk release.");
    Btn(r, L"Install", 0xE896, true, [name] { DeskAppInstall(name); UiPost([] { Show(kPgApps); }); })->va = Al::Center; return true;
}
void PageDrawer(View* col) {
    Head(col, 0xEC50, nullptr, L"DeskDrawer", L"Files and folders. Changes reach DeskDrawer right away.");
    if (NotInstalled(col, L"DeskDrawer")) return;
    Json j = DeskDrawerSettings(); auto B = [&](const wchar_t* k, bool def) { auto* v = j.Find(k); return v && v->t == Json::Bool ? v->b : def; };
    auto set = [](const wchar_t* k) { ws key = k; return [key](bool v) { DeskDrawerSet(key, v ? L"1" : L"0"); }; };
    auto* c = Card(col, L"Instead of File Explorer");
    Row(c, 0xE8B7, L"Open folders with DeskDrawer", L"Folders, drives and Win+E open in DeskDrawer. Off gives them back to File Explorer.", DeskDrawerIsDefault(), set(L"Default"));
    Row(c, 0xE8E5, L"Answer other apps' Open and Save", L"When Word, Chrome or any app asks where to open or save, DeskDrawer answers instead of Windows' window.", B(L"TakeOverDialogs", false), set(L"TakeOverDialogs"));
    c = Card(col, L"What you see");
    Row(c, 0xE7B3, L"Show hidden items", L"Hidden and system files are listed, dimmed. Ctrl+H flips it from any folder.", B(L"ShowHidden", false), set(L"ShowHidden"));
    c = Card(col, L"Speed");
    Row(c, 0xE945, L"Keep ready in the background", L"Closing the window keeps DeskDrawer ready, so the next folder opens in about half a second. Uses some memory.", B(L"KeepReady", true), set(L"KeepReady"));
    {
        RowBase(c, 0xE8CB, nullptr, L"Scrolling speed", L"How far a turn of the wheel or a touchpad swipe moves the folder.");
        double speeds[] = {0.4, 0.7, 1, 1.5}; double now = 1; if (auto* v = j.Find(L"ScrollSpeed")) if (v->t == Json::Num) now = v->n;
        int chosen = 2; for (int i = 0; i < 4; i++) if (fabs(speeds[i] - now) < 0.01) chosen = i;
        auto* sw = MkBox(c, Lay::V); sw->margin = Thick(64, 0, 12, 10);
        dm::Strip(sw, {L"Slower", L"Slow", L"Normal", L"Fast"}, chosen, 4, [](int i) { const wchar_t* v[] = {L"0.4", L"0.7", L"1", L"1.5"}; DeskDrawerSet(L"ScrollSpeed", v[i]); UiOnce(400, [] { Show(kPgDrawer); }); });
    }
    Row(c, 0xE7F4, L"Use the graphics card", L"Smoother on very large screens, about 85 MB more memory. From DeskDrawer's next start.", B(L"Gpu", false), set(L"Gpu"));
    c = Card(col, L"");
    LinkRow(c, 0xE8A7, L"Open DeskDrawer", L"", [] { Launch(DeskAppExe(L"DeskDrawer")); });
}
void PageTune(View* col) {
    Head(col, 0xE9F5, nullptr, L"DeskTune", L"Makes Windows lighter. Everything it changes is written down and can be put back.");
    if (NotInstalled(col, L"DeskTune")) return;
    auto* c = Card(col, L"Your changes");
    LinkRow(c, 0xE8A7, L"Open DeskTune", L"Choose what to switch off.", [] { Launch(DeskAppExe(L"DeskTune")); });
    LinkRow(c, 0xE777, L"Put everything back", L"Opens DeskTune and undoes every change it made (it asks first).", [] { Launch(DeskAppExe(L"DeskTune"), L"--undoall"); });
    c = Card(col, L"Administrator");
    LinkRow(c, 0xE7EF, L"Unlock services", L"Opens DeskTune as administrator: services and machine-wide switches need it.", [] { Launch(DeskAppExe(L"DeskTune"), L"", true); });
}

void PageHelp(View* col) {
    Head(col, 0xE897, nullptr, L"Help", L"Version, reporting a problem, restarting DeskBar.");
    auto* c = Card(col, L"About");
    { ws v = UpdateDay(UpdateSelfBuilt()); auto* t = Dim(c, v.empty() ? ws(L"DeskBar") : L"DeskBar, version of " + v + L".", 13); t->margin = Thick(12, 10, 12, 10); }
    c = Card(col, L"Report a problem");
    Row(c, 0xEBE8, L"Report a bug", L"Adds a Report a bug item to the bar's right-click menu. What you type and DeskBar's recent log go to the developer only when you press Send.", S.bugReports, [](bool v) { S.bugReports = v; });
    LinkRow(c, 0xE8A7, L"Open the bug form in the browser", L"Works for all Desk apps, with or without DeskBar's menu item.", [] { ShellExecuteW(nullptr, L"open", L"https://docs.google.com/forms/d/e/1FAIpQLSerXcJ-ztyA7ffOJmqfYZWivIRIr5ByGf7IG-ByocP2SqNf3A/viewform", nullptr, nullptr, SW_SHOWNORMAL); });
    c = Card(col, L"DeskBar itself");
    auto* b = MkBox(c, Lay::H); b->pad = Thick(10); b->gap = 8;
    Btn(b, L"Restart DeskBar", 0xE777, false, [] { AppQuit(true); });
    Btn(b, L"Quit", 0xE7E8, false, [] { AppQuit(false); });
    auto* q = Dim(c, L"Quitting gives Windows its own taskbar back.", 12); q->margin = Thick(12, 0, 12, 10);
    ResetRow(col, kPgHelp, [] { S.bugReports = false; });
}


const struct { wchar_t glyph; int icon; const wchar_t* name; void (*build)(View*); } kPages[] = {
    {0xE90C, 0, L"Taskbar", PageTaskbar}, {0xE7F4, 0, L"Screens and windows", PageScreens}, {0, 2, L"DeskMode", PageDeskMode},
    {0xE790, 0, L"Colours", PageColours}, {0xEC50, 0, L"DeskDrawer", PageDrawer}, {0xE9F5, 0, L"DeskTune", PageTune},
    {0xE71D, 0, L"Desk apps", PageApps}, {0xE7E8, 0, L"Start-up and updates", PageStartup}, {0xE897, 0, L"Help", PageHelp}};
// ---- search: every setting by name, with a few extra words people might type
struct FindItem { int page; const wchar_t* title; const wchar_t* words; };
const FindItem kFind[] = {
    {kPgTaskbar, L"Windows key opens DeskBar's Start", L"start menu win key windows"}, {kPgTaskbar, L"Battery percentage", L"battery power charge"},
    {kPgTaskbar, L"Media player", L"music song spotify play"}, {kPgTaskbar, L"DeskMode button", L"refresh rate hz"}, {kPgTaskbar, L"Search box", L"google find web"},
    {kPgTaskbar, L"Clipboard history", L"copy paste snippets"}, {kPgTaskbar, L"Windows key + V opens it", L"win v paste clipboard"},
    {kPgTaskbar, L"Magnify apps under the mouse", L"zoom icons hover animation effect"},
    {kPgScreens, L"Same place on the next screen", L"mouse cursor monitor height bridge"}, {kPgScreens, L"Edge resistance", L"mouse cursor monitor sticky"},
    {kPgScreens, L"Snap onto one screen", L"window two monitors"}, {kPgScreens, L"Keep the size in proportion", L"window resize monitors"},
    {kPgScreens, L"Rescue windows", L"unplugged monitor lost offscreen"}, {kPgScreens, L"Popups follow their window", L"dialog monitor"},
    {kPgDeskMode, L"Go max when docked", L"charger monitor refresh performance"}, {kPgDeskMode, L"Undo when undocked", L"charger monitor restore"},
    {kPgDeskMode, L"F11 goes borderless in games", L"minecraft fullscreen"}, {kPgDeskMode, L"Hands off during games", L"fullscreen fortnite"},
    {kPgDeskMode, L"Choose what Go max and Go easy do", L"presets power energy saver rate"}, {kPgDeskMode, L"Shortcuts", L"keys hotkey ctrl alt"},
    {kPgColours, L"Same colour for every app", L"color theme accent dark light"},
    {kPgDrawer, L"Open folders with DeskDrawer", L"explorer default win e"}, {kPgDrawer, L"Answer other apps' Open and Save", L"dialog file picker save as"},
    {kPgDrawer, L"Show hidden items", L"system files"}, {kPgDrawer, L"Keep ready in the background", L"fast memory startup"},
    {kPgDrawer, L"Scrolling speed", L"wheel touchpad"}, {kPgDrawer, L"Use the graphics card", L"gpu smooth"},
    {kPgTune, L"Put everything back", L"undo restore"}, {kPgTune, L"Unlock services", L"administrator admin"},
    {kPgApps, L"Look for updates", L"install version"},
    {kPgStartup, L"Start DeskBar when I sign in", L"startup boot login autostart"}, {kPgStartup, L"Look for updates once a day", L"update version"},
    {kPgStartup, L"Your settings", L"backup save restore export import new pc"},
    {kPgHelp, L"Report a bug", L"problem feedback"}, {kPgHelp, L"Restart DeskBar", L"quit close"},
};
std::vector<const FindItem*> FindMatches(const ws& q) {
    std::vector<const FindItem*> out; std::vector<ws> parts; ws cur;
    for (wchar_t ch : q) { if (ch == L' ') { if (!cur.empty()) parts.push_back(cur); cur.clear(); } else cur += ch; }
    if (!cur.empty()) parts.push_back(cur);
    if (parts.empty()) return out;
    for (auto& f : kFind) { ws hay = ws(f.title) + L" " + f.words + L" " + kPages[f.page].name; bool all = true; for (auto& p : parts) if (!ContainsI(hay, p)) { all = false; break; } if (all) out.push_back(&f); }
    return out;
}
void Jump(const FindItem& f) { g_hl = f.title; g_query.clear(); if (g_find) g_find->SetText(L"", false); Show(f.page); }
void PageSearch(View* col) {
    Head(col, 0xE721, nullptr, L"Search", L"Results for \"" + g_query + L"\".");
    auto m = FindMatches(g_query);
    if (m.empty()) { auto* c = Card(col, L""); auto* t = Dim(c, L"Nothing found. Try another word, like \"mouse\", \"update\" or \"colour\".", 13); t->margin = Thick(12, 10, 12, 10); return; }
    auto* c = Card(col, L"");
    for (auto* f : m) { const FindItem* it = f; LinkRow(c, 0xE721, f->title, ws(L"In ") + kPages[f->page].name, [it] { Jump(*it); }); }
}
void OnFind(const ws& t) {
    bool blank = true; for (wchar_t ch : t) if (ch != L' ') blank = false;
    g_query = t; g_hl.clear();
    Show(blank ? g_last : kPgSearch);
}
void DeskAppsRefresh() { if (g_sw && g_sw->hwnd && g_cur == kPgApps) Show(kPgApps); }

void Show(int page) {
    if (!g_sw || !g_sw->hwnd) return;
    g_cur = page; g_pageUpd = nullptr; g_updStatus = nullptr; g_hlView = nullptr; int gen = ++g_gen; if (page != kPgSearch) g_last = page;   // the old page's views go away below
    for (int i = 0; i < (int)g_nav.size(); i++) { bool on = i == page; g_nav[i]->bg = on ? Fill(0x14) : Brush{}; g_nav[i]->kids[0]->visible = on; g_nav[i]->kids[0]->bg = on ? dm::Glow() : Brush{}; }
    if (g_scroll->content) g_scroll->Remove(g_scroll->content);
    auto* col = MkBox(nullptr, Lay::V); col->margin = Thick(40, 34, 40, 34); if (page == kPgSearch) PageSearch(col); else kPages[page].build(col);
    g_scroll->content = g_scroll->Add(col); g_scroll->ScrollTo(0, false); g_sw->Relayout();
    if (g_hlView) {   // a search jump: bring that row into view, flash it, then let it go
        View* hv = g_hlView; g_hl.clear();
        UiOnce(60, [hv, gen] { if (gen == g_gen && g_scroll) g_scroll->ScrollTo(hv->rc.t - g_scroll->rc.t - 70); });
        UiOnce(2200, [hv, gen] { if (gen == g_gen) { hv->bg = Brush{}; hv->Invalidate(); } });
    } else g_hl.clear();
}
}

// 980 wide, 560..780 tall (layout units), centred in the work area, never bigger than the screen: 980 at 150% is 1470 px, wider than a 1280 x 800 tablet, and at 225% wider than a 1080p screen
RECT SettingsRectOn(const RECT& wk, float sc) {
    int ww = wk.right - wk.left, wh = wk.bottom - wk.top, m = (int)(16 * sc);
    int w = std::min((int)(980 * sc), ww - 2 * m), h = std::min((int)(std::clamp(wh / sc - 80, 560.f, 780.f) * sc), wh - 2 * m);
    int x = wk.left + (ww - w) / 2, y = wk.top + (wh - h) / 2; return {x, y, x + w, y + h};
}
static int g_startPage = -1;   // SettingsOpenTarget: the page a new window is built on
void OpenSettingsWindow() {
    if (g_sw && g_sw->hwnd) { ShowWindow(g_sw->hwnd, IsIconic(g_sw->hwnd) ? SW_RESTORE : SW_SHOW); SetForegroundWindow(g_sw->hwnd); return; }
    g_sw = std::make_unique<SettingsWnd>(); POINT at{}; GetCursorPos(&at);   // opens on the screen you clicked on
    HMONITOR mon = MonitorFromPoint(at, MONITOR_DEFAULTTONEAREST); MONITORINFO mi{sizeof mi}; GetMonitorInfoW(mon, &mi); UINT dx = 96, dy = 96; GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, &dx, &dy); float sc = dx / 96.f;
    RECT sr = SettingsRectOn(mi.rcWork, sc); int x = sr.left, y = sr.top, w = sr.right - sr.left, h = sr.bottom - sr.top;
    g_sw->followDpi = true;   // you can drag it to another screen: take the size Windows suggests for that screen's scaling, or the page is cut off (or swims in space) there
    g_sw->Create(0, WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX, x, y, w, h); if (!g_sw->hwnd) return;
    SetWindowTextW(g_sw->hwnd, L"DeskBar settings"); int dark = 1; DwmSetWindowAttribute(g_sw->hwnd, 20, &dark, 4);
    COLORREF cap = RGB(0x20, 0x22, 0x26); DwmSetWindowAttribute(g_sw->hwnd, 35, &cap, 4);   // the title bar in the page's own colour: one surface
    RECT cr; GetClientRect(g_sw->hwnd, &cr); RECT wr; GetWindowRect(g_sw->hwnd, &wr); SetWindowPos(g_sw->hwnd, nullptr, x, y, w + (wr.right - wr.left) - cr.right, h + (wr.bottom - wr.top) - cr.bottom, SWP_NOZORDER);
    View* r = g_sw->root; r->bg = SolidC(Raw(0x202226)); r->lay = Lay::Overlay; r->pad = Thick(0);
    auto* glowA = MkBox(r); glowA->bg = RadialRel(0.0f, 0.0f, 0.55f, 0.45f, {{0, Raw(0x1167C4, 0x90)}, {1, Raw(0x1167C4, 0)}}); glowA->hit = false;   // DeskMode's two soft glows
    auto* glowB = MkBox(r); glowB->bg = RadialRel(1.0f, 1.0f, 0.6f, 0.5f, {{0, Raw(0x1FA7B9, 0x60)}, {1, Raw(0x1FA7B9, 0)}}); glowB->hit = false;
    auto* main = MkBox(r, Lay::H);
    auto* rail = MkBox(main, Lay::V); rail->fw = 272; rail->pad = Thick(18, 22, 16, 18); rail->gap = 4;
    {
        auto* id = MkBox(rail, Lay::H); id->gap = 12; id->margin = Thick(6, 0, 0, 22);
        auto* tile = MkBox(id, Lay::Overlay); tile->fw = tile->fh = 38; tile->radius = 10; tile->bg = SolidB(K::Accent); tile->va = Al::Center;
        { auto* p = MkPic(tile, IconRes(1, 32), 22); p->ha = Al::Center; }
        auto* tx = MkBox(id, Lay::V); tx->va = Al::Center; MkLabel(tx, L"DeskBar", FText(16, 600)); Dim(tx, L"Settings", 12);
    }
    {   // the search box
        auto* sb = MkBox(rail, Lay::H); sb->radius = 10; sb->pad = Thick(12, 10, 12, 10); sb->gap = 8; sb->margin = Thick(0, 0, 0, 14); sb->bg = Fill(0x10); sb->borderW = 1; sb->border = Raw(0xFFFFFF, 0x14);
        auto* g = MkGlyph(sb, 0xE721, 13, Raw(kSoft)); g->va = Al::Center;
        g_find = sb->Add(new TextBox()); g_find->star = 1; g_find->font = FText(15); g_find->placeholder = L"Search settings"; g_find->va = Al::Center;
        g_find->onChange = [](const ws& t) { OnFind(t); };
        g_find->onEnter = [] { auto m = FindMatches(g_query); if (!m.empty()) Jump(*m[0]); };
    }
    g_nav.clear();
    auto* ns = rail->Add(new Scroll()); ns->star = 1; auto* nv = MkBox(nullptr, Lay::V); nv->gap = 2; ns->content = ns->Add(nv);   // the menu scrolls on a short screen
    const wchar_t* groups[] = {L"BAR AND SCREENS", nullptr, nullptr, L"LOOK", L"YOUR APPS", nullptr, L"SUITE", nullptr, nullptr};
    for (int i = 0; i < (int)(sizeof kPages / sizeof kPages[0]); i++) {
        if (groups[i]) { auto* h = MkLabel(nv, groups[i], FText(12, 600), Col(K::White, 0x80)); h->margin = Thick(8, i ? 14 : 4, 0, 6); }
        auto* n = MkBox(nv, Lay::H); n->hit = true; n->radius = 10; n->pad = Thick(0, 10, 12, 10); n->gap = 12; n->bgHover = Fill(0x0C);
        auto* bar = MkBox(n); bar->fw = 3; bar->fh = 18; bar->radius = 1.5f; bar->va = Al::Center; bar->margin = Thick(0, 0, 0, 0);
        if (kPages[i].icon) { MkPic(n, IconRes(kPages[i].icon, 32), 20); } else { auto* g = MkGlyph(n, kPages[i].glyph, 18, Raw(kSoft)); g->va = Al::Center; g->fw = 20; }
        auto* l = MkLabel(n, kPages[i].name, FText(15)); l->va = Al::Center;
        n->onClick = [i] { g_query.clear(); g_hl.clear(); if (g_find) g_find->SetText(L"", false); Show(i); }; g_nav.push_back(n);
    }
    // an update that is out shows on every page, not only on Start-up and updates
    g_railUpd = Btn(rail, L"Update now", 0xE896, true, [] { UpdateNow(); }); g_railUpd->margin = Thick(0, 0, 0, 12); g_railUpd->visible = UpdateNewer() && !UpdateBusy();
    UpdateListen([] {
        if (!g_sw || !g_sw->hwnd) return;
        if (g_railUpd) g_railUpd->Show(UpdateNewer() && !UpdateBusy());
        if (g_pageUpd) g_pageUpd->Show(UpdateNewer());
        if (g_updStatus) g_updStatus->Set(UpdateStatus().empty() ? ws(L"Not checked yet.") : UpdateStatus());
        DeskAppsRefresh();   // DeskBar's own line on the Desk apps page
    });
    { auto* w = LinkRow(rail, 0xE713, L"Windows Settings", L"", [] { Launch(L"ms-settings:"); }); w->margin = Thick(0, 0, 0, 8); }   // the gears open this window now: Windows' own stays a click away
    auto* foot = Dim(rail, L"Changes apply right away.", 12); foot->margin = Thick(8, 0, 0, 0);
    { auto* d = MkBox(main); d->fw = 1; d->bg = Fill(0x0E); }
    g_scroll = main->Add(new Scroll()); g_scroll->star = 1;
    int start = std::max(g_startPage, 0); wchar_t e[8]{}; if (g_startPage < 0 && GetEnvironmentVariableW(L"DB3_SETPAGE", e, 8)) start = std::clamp(_wtoi(e), 0, 8);   // dev: which page a snapshot shows
    Show(start);
    ShowWindow(g_sw->hwnd, SW_SHOW); SetForegroundWindow(g_sw->hwnd);
    g_sw->onDeactivate = nullptr;
}
void SettingsSnapshot(const ws& file) { if (g_sw && g_sw->hwnd) g_sw->Snapshot(file); }   // dev: --open settings --snap ms

void DeskAppsChanged() { DeskAppsRefresh(); }   // deskapps.cpp: an app's state changed
int PageNamed(const ws& n) { return n == L"help" ? kPgHelp : n == L"startup" ? kPgStartup : n == L"screens" ? kPgScreens : n == L"colours" ? kPgColours : n == L"drawer" ? kPgDrawer : n == L"tune" ? kPgTune : n == L"apps" ? kPgApps : n == L"deskmode" ? kPgDeskMode : kPgTaskbar; }
void SettingsShowPage(const ws& name) { Show(PageNamed(name)); }   // dev snapshots: --open settings --page colours
// Another Desk app's Settings (DeskDrawer, DeskTune) opens this window at its page: one settings window for the suite. code: 1 DeskDrawer, 2 DeskTune, 3 Colours.
// The codes are the other apps' (Theme.cs DeskSettings.Open: "deskdrawer" 1, "desktune" 2, "colours" 3); 4 is DeskMode's own gear; anything else the Taskbar page.
int SettingsPageForCode(int code) { return code == 1 ? kPgDrawer : code == 2 ? kPgTune : code == 3 ? kPgColours : code == 4 ? kPgDeskMode : kPgTaskbar; }
void SettingsOpenFromApp(int code) { if (code == 5) { OpenColourEditor(false); return; }   // DeskDrawer / DeskTune: "edit the shared colour"
    OpenSettingsWindow(); Show(SettingsPageForCode(code)); if (g_sw && g_sw->hwnd) ForceForeground(g_sw->hwnd); }
// A colour change restarts DeskBar: the window comes back on the page it was on
void SettingsReopenAfterRestart() { if (g_sw && g_sw->hwnd && IsWindowVisible(g_sw->hwnd)) WriteAtomic(DataPath(L"reopen-settings.txt"), std::to_string(g_cur == kPgSearch ? g_last : g_cur)); }
void SettingsReopenCheck() {
    std::string d; ws p = DataPath(L"reopen-settings.txt"); if (!ReadAll(p, d)) return; DeleteFileW(p.c_str());
    int page = atoi(d.c_str()); if (page < 0 || page >= (int)(sizeof kPages / sizeof kPages[0])) return;
    OpenSettingsWindow(); Show(page);
}

// Start's search: Desk's own Settings. A page is found by its name and a few words people type; a setting by the same words the in-window search uses.
const std::vector<DeskSettingEntry>& DeskSettingEntries() {
    static std::vector<DeskSettingEntry> v;
    if (v.empty()) {
        const wchar_t* pw[] = {L"bar start menu tray clock", L"monitors mouse cursor snap resize", L"refresh rate go max go easy", L"color colors colour theme accent dark light personalization themes", L"files folders explorer open save",
            L"memory services speed", L"installed apps update", L"startup boot sign in backup", L"support bug report"};
        for (int i = 0; i < (int)(sizeof kPages / sizeof kPages[0]); i++) v.push_back({kPages[i].name, pw[i], L"Desk settings", Fmt(L"desk:page:%d", i)});
        for (int i = 0; i < (int)(sizeof kFind / sizeof kFind[0]); i++) v.push_back({kFind[i].title, kFind[i].words, ws(L"Desk settings \u00B7 ") + kPages[kFind[i].page].name, Fmt(L"desk:find:%d", i)});
    }
    return v;
}
void SettingsOpenTarget(const ws& t) {   // desk:page:N or desk:find:N
    bool find = StartsI(t, L"desk:find:"); int n = t.size() > 10 ? _wtoi(t.c_str() + 10) : -1, np = (int)(sizeof kPages / sizeof kPages[0]), nf = (int)(sizeof kFind / sizeof kFind[0]);
    if (n < 0 || n >= (find ? nf : np)) return;
    int page = find ? kFind[n].page : n; g_hl = find ? kFind[n].title : L"";
    if (g_sw && g_sw->hwnd) { g_query.clear(); if (g_find) g_find->SetText(L"", false); Show(page); OpenSettingsWindow(); }   // already up: change the page, then bring it forward
    else { g_startPage = page; OpenSettingsWindow(); g_startPage = -1; }   // new: built on that page, shown once
    if (g_sw && g_sw->hwnd) ForceForeground(g_sw->hwnd);
}
