#include "pch.h"
#include "quick.h"
#include <ras.h>
#include <raserror.h>
#pragma comment(lib, "rasapi32.lib")

// Quick Settings pages that replace a trip to Windows' own panels: Project (screen layout), VPN and Focus (Do not disturb).

// ---------------------------------------------------------------- Do not disturb
// Windows has no public switch for it. This is the hidden one its own quick settings use (read and written on Windows 11 26300). A Windows update
// could take it away: then it can't be read (-1) or the value doesn't stick, and the button says so.
namespace {
struct __declspec(uuid("6bff4732-81ec-4ffb-ae67-b6c1bc29631f")) IQuietHoursSettings : IUnknown {
    virtual HRESULT __stdcall get_UserSelectedProfile(LPWSTR* id) = 0;
    virtual HRESULT __stdcall put_UserSelectedProfile(LPCWSTR id) = 0;
};
const CLSID kQuietHours = {0xf53321fa, 0x34f8, 0x4b7f, {0xb9, 0xa3, 0x36, 0x18, 0x77, 0xcb, 0x94, 0xcf}};
std::atomic<int> g_dnd{-2};   // -2 not asked yet, -1 can't be read, 0 off, 1 on
std::mutex g_dndLock;
std::atomic<int> g_dndSetting{0}, g_dndPresses{0};   // a press still on its way to Windows; presses so far

// Worker threads only (it talks to another process). want: -1 just read, 0 off, 1 on. Returns what Windows says afterwards.
int Dnd(int want) {
    std::lock_guard lock(g_dndLock);
    HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED); int now = -1;
    {
        ComPtr<IQuietHoursSettings> q;
        HRESULT hr = CoCreateInstance(kQuietHours, nullptr, CLSCTX_ALL, __uuidof(IQuietHoursSettings), (void**)q.GetAddressOf());
        auto read = [&] {
            LPWSTR id = nullptr; HRESULT r = SehCall([&] { return q->get_UserSelectedProfile(&id); });
            if (FAILED(r) || !id) return -1;
            int v = wcsstr(id, L"Unrestricted") ? 0 : wcsstr(id, L"QuietHoursProfile.") ? 1 : -1; CoTaskMemFree(id); return v;
        };
        if (SUCCEEDED(hr)) {
            now = read();
            if (want >= 0 && now >= 0 && now != want) {
                HRESULT w = SehCall([&] { return q->put_UserSelectedProfile(want ? L"Microsoft.QuietHoursProfile.PriorityOnly" : L"Microsoft.QuietHoursProfile.Unrestricted"); });
                now = read(); Log(L"do not disturb: set %d, result 0x%08X, now %d", want, (unsigned)w, now);
            }
        } else Log(L"do not disturb: not available 0x%08X", (unsigned)hr);
    }
    if (SUCCEEDED(co)) CoUninitialize();
    g_dnd = now; return now;
}

// ---------------------------------------------------------------- VPN (Windows' own connections, through its documented dial-up service)
struct VpnItem { ws name, book; int state = 0; };   // 0 off, 1 connecting, 2 connected
std::vector<VpnItem> g_vpn; bool g_vpnRead = false;   // UI thread
std::map<ws, ws> g_vpnBusy, g_vpnErr;                 // UI thread, by name: what is being done / what went wrong
std::set<ws> g_vpnCancel;                             // Disconnect pressed while still connecting
ws g_vpnAsk;                                          // the one last refused for want of a user name and password: the boxes are under it

std::vector<std::pair<ws, HRASCONN>> VpnLive() {
    std::vector<RASCONNW> c(1); c[0].dwSize = sizeof(RASCONNW); DWORD cb = sizeof(RASCONNW), n = 0;
    DWORD r = RasEnumConnectionsW(c.data(), &cb, &n);
    if (r == ERROR_BUFFER_TOO_SMALL) { c.resize(cb / sizeof(RASCONNW) + 1); c[0].dwSize = sizeof(RASCONNW); r = RasEnumConnectionsW(c.data(), &cb, &n); }
    std::vector<std::pair<ws, HRASCONN>> out; if (r == ERROR_SUCCESS) for (DWORD i = 0; i < n; i++) out.push_back({c[i].szEntryName, c[i].hrasconn});
    return out;
}
std::vector<VpnItem> VpnRead() {
    std::vector<VpnItem> out;
    std::vector<RASENTRYNAMEW> e(1); e[0].dwSize = sizeof(RASENTRYNAMEW); DWORD cb = sizeof(RASENTRYNAMEW), n = 0;
    DWORD r = RasEnumEntriesW(nullptr, nullptr, e.data(), &cb, &n);
    if (r == ERROR_BUFFER_TOO_SMALL) { e.resize(cb / sizeof(RASENTRYNAMEW) + 1); e[0].dwSize = sizeof(RASENTRYNAMEW); r = RasEnumEntriesW(nullptr, nullptr, e.data(), &cb, &n); }
    if (r != ERROR_SUCCESS) return out;
    auto live = VpnLive();
    for (DWORD i = 0; i < n; i++) {
        DWORD size = 0; RasGetEntryPropertiesW(e[i].szPhonebookPath, e[i].szEntryName, nullptr, &size, nullptr, nullptr);
        if (size < sizeof(RASENTRYW)) continue;
        std::vector<BYTE> buf(size); auto* p = (RASENTRYW*)buf.data(); p->dwSize = sizeof(RASENTRYW);
        if (RasGetEntryPropertiesW(e[i].szPhonebookPath, e[i].szEntryName, p, &size, nullptr, nullptr) != ERROR_SUCCESS || p->dwType != RASET_Vpn) continue;   // dial-up and broadband entries are not VPNs
        VpnItem v{e[i].szEntryName, e[i].szPhonebookPath};
        for (auto& [name, h] : live) if (name == v.name) { RASCONNSTATUSW s{}; s.dwSize = sizeof s; v.state = RasGetConnectStatusW(h, &s) == ERROR_SUCCESS && s.rasconnstate == RASCS_Connected ? 2 : 1; }
        out.push_back(v);
    }
    return out;
}
ws VpnErrorText(DWORD r) {
    if (r == ERROR_INTERACTIVE_MODE) return L"Windows has to ask you something for this one. Connect it once from VPN settings.";
    wchar_t b[256] = {}; if (RasGetErrorStringW(r, b, 256) == ERROR_SUCCESS) return Trim(b);   // some end in a line break
    return Fmt(L"Windows couldn't connect (error %lu).", r);
}
// Blocks until connected or refused. user empty = what Windows has saved. A sign-in that was typed here and worked is saved in Windows, as its own Settings does.
DWORD VpnDial(const ws& name, const ws& book, const ws& user, const ws& pass) {
    RASDIALPARAMSW p{}; p.dwSize = sizeof p; wcsncpy_s(p.szEntryName, name.c_str(), _TRUNCATE);
    BOOL saved = FALSE; RasGetEntryDialParamsW(book.c_str(), &p, &saved);
    if (!user.empty()) { wcsncpy_s(p.szUserName, user.c_str(), _TRUNCATE); wcsncpy_s(p.szPassword, pass.c_str(), _TRUNCATE); p.szDomain[0] = 0; }
    HRASCONN h = nullptr; DWORD r = RasDialW(nullptr, book.c_str(), &p, 0, nullptr, &h);
    if (r != ERROR_SUCCESS && h) RasHangUpW(h);
    if (r == ERROR_SUCCESS && !user.empty()) RasSetEntryDialParamsW(book.c_str(), &p, FALSE);
    SecureZeroMemory(p.szPassword, sizeof p.szPassword);
    return r;
}
void VpnHangUp(const ws& name) {
    for (auto& [n, h] : VpnLive()) if (n == name) {
        RasHangUpW(h);
        for (int i = 0; i < 30; i++) { RASCONNSTATUSW s{}; s.dwSize = sizeof s; if (RasGetConnectStatusW(h, &s) == ERROR_INVALID_HANDLE) break; Sleep(100); }
    }
}

// ---------------------------------------------------------------- pages
struct MorePage : View {
    QuickPanel* q; std::shared_ptr<int> life = std::make_shared<int>(0); View* body; ws sig = L"?";
    MorePage(QuickPanel* p, const wchar_t* title) : q(p) { lay = Lay::V; pad = Thick(18, 16, 18, 14); PageHeader(this, title, [p] { p->Back(); }); body = MkBox(this, Lay::V); }
    virtual ws Sig() = 0;           // what the page shows: rebuilt only when this changes (a rebuild under a finger or a half-typed password is a jump)
    virtual void Build() = 0;
    virtual void Poll() {}
    virtual void Fill() {}          // updates what is already on the page, in place
    void Sync() { ws s = Sig(); if (s != sig) { sig = s; body->Clear(); Build(); q->Relayout(); } Fill(); }
    void Note(const ws& text) { auto* l = MkLabel(body, text, FText(12.5f), Col(K::White, K::Dim)); l->wrap = true; l->margin = Thick(4, 8, 4, 0); }
    void SettingsLink(const ws& text, const wchar_t* uri) {   // Windows' own page, only when asked for
        auto* p = Pill(body, text, 0xE713, false, [uri] { ClosePanels(); Launch(uri); }); p->margin = Thick(0, 12, 0, 0);
    }
    View* Choice(wchar_t glyph, const ws& text, const ws& sub, bool chosen, std::function<void()> fn) {
        auto* c = Card(body); c->lay = Lay::H; c->gap = 14; c->minH = 52;
        if (fn) { c->hit = true; c->bgHover = SolidB(K::White, K::CardHover); c->onClick = std::move(fn); }
        if (chosen) { c->bg = SolidB(K::Accent, 0x22); c->border = Col(K::Accent, 0x70); }
        auto* g = MkGlyph(c, glyph, 17); g->va = Al::Center;
        auto* t = MkBox(c, Lay::V); t->star = 1; t->va = Al::Center; MkLabel(t, text, FText(13, 600));
        if (!sub.empty()) { auto* s = MkLabel(t, sub, FText(11.5f), Col(K::White, K::Dim)); s->wrap = true; }
        if (chosen) { auto* k = MkGlyph(c, 0xE73E, 14, Col(K::Accent)); k->va = Al::Center; }
        c->accName = text + (chosen ? L", on" : L"");
        return c;
    }
};

struct ProjectPage : MorePage {
    bool refused = false;
    ProjectPage(QuickPanel* p) : MorePage(p, L"Project") { Sync(); }
    ws Sig() override { int n; bool ext; ConnectedScreens(n, ext); return Fmt(L"%d %d %d", n, LayoutNow(), (int)refused); }
    void Poll() override { Sync(); }
    void Build() override {
        int n; bool ext; ConnectedScreens(n, ext); int now = LayoutNow();
        static const struct { int id; const wchar_t* name; wchar_t glyph; } rows[] = {{1, L"PC screen only", 0xE7F8}, {2, L"Duplicate", 0xE8C8}, {4, L"Extend", 0xEBC6}, {8, L"Second screen only", 0xE7F4}};
        for (auto& r : rows) {
            std::function<void()> fn; int id = r.id;
            if (n > 1) fn = [this, id] { std::weak_ptr<int> w = life; LayoutSwitch(id, [this, w, id] { if (!w.expired()) { refused = LayoutNow() != id; Sync(); } }); };
            auto* c = Choice(r.glyph, r.name, L"", n > 1 && now == r.id, std::move(fn)); if (n <= 1) c->opacity = 0.5f;
        }
        if (n <= 1) Note(L"No second screen is connected.");
        else if (refused) Note(L"Windows didn't switch the screens.");
    }
};

struct VpnPage : MorePage {
    TextBox *user = nullptr, *pass = nullptr;
    VpnPage(QuickPanel* p) : MorePage(p, L"VPN") { Sync(); Poll(); }
    ws Sig() override {
        ws s = g_vpnRead ? L"r" : L"";
        for (auto& v : g_vpn) s += L"|" + v.name + Fmt(L"%d%d", v.state, (int)(g_vpnAsk == v.name)) + g_vpnBusy[v.name] + g_vpnErr[v.name];
        return s;
    }
    void Poll() override {
        std::weak_ptr<int> w = life;
        VpnRefresh([this, w] { if (!w.expired()) Sync(); });
    }
    // connect or disconnect on a worker; the page shows what is going on, and keeps the answer if it was closed meanwhile
    void Do(const VpnItem& v, const ws& u, const ws& pw) {
        ws name = v.name, book = v.book; bool off = v.state != 0;
        if (!g_vpnBusy[name].empty() && !off) return;
        if (off && g_vpnBusy[name] == L"Connecting…") g_vpnCancel.insert(name);
        g_vpnBusy[name] = off ? L"Disconnecting…" : L"Connecting…"; g_vpnErr[name].clear();
        std::weak_ptr<int> w = life;
        std::thread([this, w, name, book, u, pw = ws(pw), off]() mutable {   // its own copy, wiped after the dial
            DWORD r = 0; if (off) VpnHangUp(name); else r = VpnDial(name, book, u, pw);
            if (!pw.empty()) SecureZeroMemory(&pw[0], pw.size() * sizeof(wchar_t));
            auto now = VpnRead();
            UiPost([this, w, name, off, r, now] {
                Log(L"vpn: %s, result %lu", off ? L"disconnect" : L"connect", r);
                g_vpn = now; g_vpnRead = true; g_vpnBusy[name].clear();
                if (!off && g_vpnCancel.erase(name)) g_vpnErr[name].clear();   // cancelled with the button: the dial's error is no news
                else if (r == ERROR_AUTHENTICATION_FAILURE) { g_vpnAsk = name; g_vpnErr[name] = L"Windows has no sign-in saved for this, or it was refused."; }
                else { if (!r && g_vpnAsk == name) g_vpnAsk.clear(); g_vpnErr[name] = r && !off ? VpnErrorText(r) : ws(); }
                if (!w.expired()) Sync();
            });
        }).detach();
        UiOnce(0, [this, w] { if (!w.expired()) Sync(); });   // not inside the click: the rebuild deletes the pressed button
    }
    void Build() override {
        user = pass = nullptr;
        if (!g_vpnRead) { Note(L"Looking…"); return; }
        if (g_vpn.empty()) Note(L"No VPN connections are set up on this PC.");
        for (auto& v : g_vpn) {
            ws busy = g_vpnBusy[v.name], err = g_vpnErr[v.name];
            ws sub = !busy.empty() ? busy : v.state == 2 ? L"Connected" : v.state == 1 ? L"Connecting…" : err.empty() ? L"Not connected" : err;
            VpnItem item = v; bool ask = g_vpnAsk == v.name && v.state == 0 && busy.empty();
            auto* c = Choice(0xE705, v.name, sub, v.state == 2, {});
            auto* b = Pill(c, v.state ? L"Disconnect" : L"Connect", 0, v.state == 0, [this, item, ask] { Do(item, ask && user ? user->text : ws(), ask && pass ? pass->text : ws()); });
            b->va = Al::Center; b->accName = (v.state ? L"Disconnect " : L"Connect ") + v.name;
            if (ask) {
                auto box = [&](const wchar_t* hint, bool secret) {
                    auto* f = MkBox(body); f->radius = 8; f->pad = Thick(12, 8); f->margin = Thick(0, 0, 0, 6); f->bg = SolidB(K::Black, 0x40);
                    auto* t = f->Add(new TextBox()); t->placeholder = hint; t->password = secret; t->accName = hint; return t;
                };
                user = box(L"User name", false); pass = box(L"Password", true);
                pass->onEnter = [this, item] { if (!user->text.empty()) Do(item, user->text, pass->text); };
            }
        }
        SettingsLink(L"VPN settings", L"ms-settings:network-vpn");
    }
};

struct FocusPage : MorePage {
    Label* status = nullptr; Toggle* tg = nullptr; bool failed = false;
    FocusPage(QuickPanel* p) : MorePage(p, L"Focus") { Sync(); Poll(); }
    ws Sig() override { return Fmt(L"%d %d", std::min(g_dnd.load(), 0), (int)failed); }   // on and off are filled in place, so the switch never jumps
    void Poll() override { std::weak_ptr<int> w = life; DndRefresh([this, w] { if (!w.expired()) Sync(); }); }
    void Fill() override {
        if (!status) return; int v = g_dnd; int64_t until = TimersState().dndOff;
        status->Set(v != 1 ? ws(L"Off") : until ? L"On until " + TimeOfDay(until) : ws(L"On"));
        if (tg->on != (v == 1)) tg->Set(v == 1);
    }
    void Set(bool on, int minutes) {
        TimersState().dndOff = on && minutes ? UnixMs() + minutes * 60000LL : 0; TimersChanged();
        g_dndSetting++; g_dndPresses++;
        g_dnd = on ? 1 : 0; Fill();   // shown at once; put right below if Windows says otherwise
        std::weak_ptr<int> w = life;
        std::thread([this, w, on] {
            int now = Dnd(on ? 1 : 0);
            UiPost([this, w, on, now] {
                g_dndSetting--;
                if (now != (on ? 1 : 0)) { TimersState().dndOff = 0; TimersChanged(); }
                if (!w.expired()) { failed = now != (on ? 1 : 0); Sync(); }
            });
        }).detach();
    }
    void Build() override {
        status = nullptr; tg = nullptr; int v = g_dnd;
        if (v == -2) { Note(L"Looking…"); return; }
        if (v < 0) { Note(L"DeskBar can't read Do not disturb on this version of Windows."); SettingsLink(L"Focus settings", L"ms-settings:quietmomentshome"); return; }
        auto* row = Card(body); row->lay = Lay::H; row->gap = 12;
        auto* t = MkBox(row, Lay::V); t->star = 1; t->va = Al::Center; MkLabel(t, L"Do not disturb", FText(14, 600));
        status = MkLabel(t, L"", FText(12), Col(K::White, K::Dim));
        tg = row->Add(new Toggle()); tg->va = Al::Center; tg->Set(v == 1); tg->accName = L"Do not disturb"; tg->onChange = [this](bool on) { Set(on, 0); };
        SectionLabel(body, L"Turn on for")->margin = Thick(4, 10, 2, 8);
        auto* chips = MkBox(body, Lay::Wrap); chips->gap = 8;
        for (auto [m, name] : {std::pair{30, L"30 minutes"}, {60, L"1 hour"}, {120, L"2 hours"}}) Pill(chips, name, 0, false, [this, m] { Set(true, m); });
        if (failed) Note(L"Windows didn't let DeskBar change Do not disturb.");
        SettingsLink(L"Focus settings", L"ms-settings:quietmomentshome");
    }
};
}

// ---------------------------------------------------------------- what the main page and the timers use
View* MakeProjectPage(QuickPanel* q) { return new ProjectPage(q); }
View* MakeVpnPage(QuickPanel* q) { return new VpnPage(q); }
View* MakeFocusPage(QuickPanel* q) { return new FocusPage(q); }
bool VpnIsOn() { for (auto& v : g_vpn) if (v.state == 2) return true; return false; }
int DndCached() { return g_dnd; }
void VpnRefresh(std::function<void()> done) {
    static std::atomic<bool> busy{false}; static std::vector<std::function<void()>> waiting;   // waiting: UI thread
    waiting.push_back(std::move(done)); if (busy.exchange(true)) return;
    std::thread([] {
        auto now = VpnRead();
        UiPost([now] { g_vpn = now; g_vpnRead = true; busy = false; auto w = std::move(waiting); waiting.clear(); for (auto& f : w) f(); });
    }).detach();
}
void DndRefresh(std::function<void()> done) { std::thread([done] { Dnd(-1); UiPost(done); }).detach(); }
void DndTimeUp() {
    std::thread([presses = g_dndPresses.load()] {   // right after a wake or a sign-in Windows may not answer yet: tried for a minute, unless a button is pressed meanwhile
        Log(L"do not disturb: its time is up");
        for (int i = 0; i < 6 && presses == g_dndPresses && Dnd(0) != 0; i++) Sleep(10000);
    }).detach();
}
// While a turn-off time waits: switched off somewhere else means that time is over too, or it would later switch off a Do not disturb turned on by hand.
void DndWatch() {
    std::thread([] { if (Dnd(-1) == 0) UiPost([] { if (!g_dndSetting && TimersState().dndOff) { TimersState().dndOff = 0; TimersChanged(); } }); }).detach();
}
void QuickMoreTick(View* page) { if (auto* p = dynamic_cast<MorePage*>(page)) p->Poll(); }

// Reads only: it must not switch a screen, dial a VPN or change Do not disturb.
bool QuickMoreSelfTest(ws& detail) {
    int dnd = Dnd(-1); auto vpn = VpnRead(); int n; bool ext; ConnectedScreens(n, ext);
    ws bad; if (dnd < 0) bad = L"do not disturb can't be read; ";
    if (VpnErrorText(ERROR_AUTHENTICATION_FAILURE).empty()) bad += L"no error text; ";
    detail = bad + Fmt(L"(do not disturb %d, %d VPN connections, %d screens, layout %d)", dnd, (int)vpn.size(), n, LayoutNow());
    return bad.empty();
}
