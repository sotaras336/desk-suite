#include "pch.h"
#include "netpages.h"
#include "dmstyle.h"
#include "widgets.h"

// Desk settings > Wi-Fi and Bluetooth. A page is built at once from what DeskBar already knows; everything else is read on workers and filled in.
// Only the part that changed is rebuilt, and never one with a form being typed into.
namespace {
using dm::Fill;
const wchar_t* kDash = L"\u2014";

// One read at a time per kind: a Windows call that never returns costs one sleeping thread, not one every two seconds.
template <class T> struct Reader {
    std::vector<std::function<void(const T&)>> waiting; bool busy = false, have = false; T last{}; uint64_t since = 0;
    void Get(std::function<T()> read, std::function<void(const T&)> done) {
        if (waiting.size() > 3) waiting.erase(waiting.begin());
        waiting.push_back(std::move(done)); if (busy) return; busy = true; since = Now();
        std::thread([this, read] {
            T v{}; try { v = read(); } catch (...) { Log(L"settings net pages: a read failed"); }
            UiPost([this, v] { last = v; have = true; busy = false; auto w = std::move(waiting); waiting.clear(); for (auto& f : w) f(last); });
        }).detach();
    }
    bool Stuck() const { return busy && !have && Now() - since > 8000; }
};
struct Cache {   // what the pages last read: a second visit shows it at once
    Reader<WifiLink> link; Reader<std::vector<WifiSaved>> saved; Reader<std::vector<BtInfo>> bt;
    bool scanned = false;
};
Cache* g_cache = new Cache();   // never destroyed: a worker may still be answering while DeskBar exits

// a one-off write, off the screen thread
template <class T> void Run(std::function<T()> work, std::function<void(T)> done) {
    std::thread([work, done] { T v{}; try { v = work(); } catch (...) {} UiPost([done, v] { done(v); }); }).detach();
}

struct Page : View {
    std::shared_ptr<int> life = std::make_shared<int>(0); UINT_PTR timer = 0; int ticks = 0; uint64_t born = Now();
    Page() { lay = Lay::V; }
    ~Page() override { if (timer) UiKillTimer(timer); }
    std::weak_ptr<int> Alive() { return life; }
    bool Shown() const { return wnd && wnd->hwnd && IsWindowVisible(wnd->hwnd) && !IsIconic(wnd->hwnd); }
    void Start(UINT ms) { timer = UiTimer(ms, [this] { if (Shown()) Tick(++ticks); }); }
    virtual void Tick(int) {}
    virtual bool Busy() const { return false; }   // Windows may be asking something about it, and the answer shows here
    void Later(UINT ms, std::function<void()> f) { std::weak_ptr<int> w = life; UiOnce(ms, [w, f] { if (!w.expired()) f(); }); }
    int Ms() const { return (int)(Now() - born); }
};
#define GUARD auto w_ = Alive();
#define IFALIVE if (w_.expired()) return;

void Put(Toggle* t, bool v) { t->on = v; t->knob = v ? 1.f : 0.f; }   // drawn where it stands: a freshly built switch must not slide
Toggle* SwitchRow(View* card, wchar_t glyph, const ws& title, const ws& desc, bool v, std::function<void(bool)> f) {
    auto* r = sw::RowBase(card, glyph, title, desc); r->hit = true; r->bgHover = Fill(0x08); r->accName = title;
    auto* t = r->Add(new Toggle()); t->va = Al::Center; Put(t, v); t->accName = title;
    t->onChange = f; r->onClick = [t, f] { t->Set(!t->on); f(t->on); };
    return t;
}
// a list row: icon, two lines, room for buttons on the right
struct Item { View* row; View* side; Label* sub; };
Item MkItem(View* card, wchar_t glyph, const ws& title, const ws& sub) {
    auto* r = sw::RowBase(card, glyph, title, L""); Item it{r, nullptr, nullptr};
    auto* tx = r->kids[1]; it.sub = sw::Dim(tx, sub, 12.5f); it.sub->visible = !sub.empty();
    it.side = MkBox(r, Lay::H); it.side->gap = 8; it.side->va = Al::Center; return it;
}
View* Small(View* parent, const ws& text, wchar_t glyph, bool primary, const ws& name, std::function<void()> fn) {
    auto* b = sw::Btn(parent, text, glyph, primary, std::move(fn)); b->va = Al::Center; b->pad = Thick(12, 7); b->accName = name.empty() ? text : text + L" " + name; return b;
}
void More(View* side, bool open, const ws& name, std::function<void()> fn) {
    auto* b = IconBtn(side, open ? 0xE70E : 0xE70D, 32, 11, std::move(fn)); b->bg = Brush{}; b->va = Al::Center; b->tip = open ? L"Less" : L"More"; b->accName = L"More " + name;
}
View* Under(View* card) { auto* v = MkBox(card, Lay::V); v->margin = Thick(64, 0, 12, 10); v->gap = 8; return v; }
View* Acts(View* parent) { auto* v = MkBox(parent, Lay::Wrap); v->gap = 8; return v; }
void Note(View* card, const ws& text) { auto* d = sw::Dim(card, text, 13); d->margin = Thick(12, 10, 12, 10); }
void Confirm(View* under, const ws& question, const ws& yes, const ws& name, std::function<void()> go, std::function<void()> no) {
    sw::Dim(under, question, 13); auto* a = Acts(under); Small(a, yes, 0xE74D, true, name, std::move(go)); Small(a, L"Cancel", 0, false, name, std::move(no));
}
TextBox* Field(View* parent, const ws& hint, bool secret, View** boxOut = nullptr) {
    auto* wrap = MkBox(parent, Lay::V); wrap->gap = 4; sw::Dim(wrap, hint, 12);
    auto* box = MkBox(wrap, Lay::H); box->radius = 8; box->pad = Thick(12, 6, 6, 6); box->bg = Fill(0x10); box->borderW = 1; box->border = dm::Raw(0xFFFFFF, 0x30); box->hit = true; box->gap = 6;
    auto* tb = box->Add(new TextBox()); tb->star = 1; tb->password = secret; tb->va = Al::Center; tb->accName = hint; tb->placeholder = L"";
    if (secret) {
        auto* eye = IconBtn(box, 0xE7B3, 28, 12); eye->bg = Brush{}; eye->tip = L"Show what you typed"; eye->accName = L"Show what you typed";
        eye->onClick = [tb, eye] { tb->password = !tb->password; static_cast<Glyph*>(eye->kids[0])->Set(tb->password ? 0xE7B3 : 0xED1A); tb->Invalidate(); };
    } else { auto* gap = MkBox(box); gap->fh = 28; gap->fw = 0; }
    if (boxOut) *boxOut = wrap; return tb;
}
const wchar_t* Strength(int bars) { return bars >= 4 ? L"Strong signal" : bars == 3 ? L"Good signal" : bars == 2 ? L"Fair signal" : L"Weak signal"; }

// ================================================================ Wi-Fi
struct WifiPg : Page {
    Toggle* tg = nullptr; View *now = nullptr, *nearBox = nullptr, *hiddenBox = nullptr, *savedBox = nullptr; Label* scanText = nullptr;
    Label *fSignal = nullptr, *fSec = nullptr, *fBand = nullptr, *fSpeed = nullptr, *fIp = nullptr, *fGate = nullptr, *fDns = nullptr, *fMac = nullptr, *state = nullptr;
    std::vector<WifiNet> nets; bool access = true, scanning = false; uint64_t holdSwitch = 0;
    ws nowSig = L"?", nearSig = L"?", savedSig = L"?";
    ws ask;                                   // which "are you sure" is open: "now", or a saved network's name
    ws open, busy, noteFor, note;             // nearby: the network whose password form is open, the one being joined, and the line under one
    TextBox *pwd = nullptr, *user = nullptr; ws typed, typedUser;
    ws openSaved, shownKey, keyNote;          // saved: the expanded network, its password once asked for (kept only while it is on screen)
    bool wasOn = false, hidden = false, hAuto = true, hBusy = false; int hSec = 1; TextBox *hName = nullptr, *hPass = nullptr; View* hPassBox = nullptr; Label* hErr = nullptr; View* hJoin = nullptr;

    bool On() const { return Net().state().wifiOn; }
    bool Busy() const override { return !busy.empty() || hBusy; }
    void Build() {
        NetState ns = Net().state();
        sw::Head(this, 0xE701, L"Wi-Fi", L"Your network, the ones nearby and the ones this PC remembers.");
        auto* c = sw::Card(this, L"");
        tg = SwitchRow(c, 0xE701, L"Wi-Fi", ns.wifiPresent ? L"" : L"This PC has no Wi-Fi adapter turned on in Windows.", ns.wifiOn, [this](bool on) { holdSwitch = Now() + 4000; Net().setWifi(on); });
        now = MkBox(this, Lay::V); nearBox = MkBox(this, Lay::V); hiddenBox = MkBox(this, Lay::V); savedBox = MkBox(this, Lay::V);
        nets = Net().lastScan(); wasOn = ns.wifiOn;
        RenderAll();
        ReadNow(); ReadSaved(); Scan(true); Start(2000);
    }
    void Tick(int n) override {
        NetState ns = Net().state();
        if (Now() > holdSwitch && tg->on != ns.wifiOn) { tg->Set(ns.wifiOn); tg->Invalidate(); }
        if (ns.wifiOn && !wasOn) Scan(true);   // turned on, here or anywhere else
        wasOn = ns.wifiOn;
        hiddenBox->Show(ns.wifiOn); RenderNow(); ReadNow();
        if (g_cache->link.Stuck() && state) state->Set(L"Windows isn't answering. Close this window and try again.");
        if (n % 5 == 0) { Scan(false); if (openSaved.empty() && ask.empty()) ReadSaved(); }
        RenderNear(); RenderSaved();
    }
    void ReadNow() {
        GUARD
        g_cache->link.Get(Net().link, [this, w_](const WifiLink&) { IFALIVE RenderNow(); });
    }
    void ReadSaved() {
        GUARD
        g_cache->saved.Get(Net().saved, [this, w_](const std::vector<WifiSaved>&) { IFALIVE RenderSaved(); });
    }
    void Scan(bool fresh) {
        if (!On() || scanning) return; scanning = true; GUARD
        if (fresh && scanText) scanText->Set(L"Looking\u2026");
        Net().scan(fresh, [this, w_](bool ok, std::vector<WifiNet> v) {
            IFALIVE scanning = false; access = ok; if (scanText) scanText->Set(L"");
            if (ok && !v.empty()) nets = v;
            g_cache->scanned = true;
            RenderNear();
        });
    }
    void RenderAll() { RenderNow(); RenderNear(); RenderHidden(); hiddenBox->visible = On(); RenderSaved(); }

    // ---- the network we are on
    void RenderNow() {
        NetState ns = Net().state(); const WifiLink& l = g_cache->link.last; bool have = g_cache->link.have;
        bool on = ns.wifiOn, con = on && (have ? l.connected : ns.kind == NetState::WiFi);
        ws name = have && l.connected ? l.ssid : ns.name;
        ws sig = Fmt(L"%d%d%d", (int)on, (int)con, (int)(con && ns.needsSignIn)) + name + L"|" + (ask == L"now" ? L"ask" : L"") + (noteFor == L"now" ? note : ws());
        if (sig != nowSig) {
            nowSig = sig; now->Clear(); state = nullptr; fSignal = fSec = fBand = fSpeed = fIp = fGate = fDns = fMac = nullptr;
            if (on) {
                auto* c = sw::Card(now, L"This network");
                Item it = MkItem(c, 0xE701, con ? name : ws(L"Not connected"), L" "); state = it.sub;
                if (con) {
                    auto fact = [&](const wchar_t* k) { auto* r = MkBox(c, Lay::H); r->pad = Thick(64, 3, 14, 3); auto* n = sw::Dim(r, k, 13); n->fw = 160; auto* v = MkLabel(r, L"\u2026", FText(13.5f)); v->star = 1; v->wrap = true; return v; };
                    fSignal = fact(L"Signal"); fSec = fact(L"Security"); fBand = fact(L"Band"); fSpeed = fact(L"Link speed"); fIp = fact(L"IP address"); fGate = fact(L"Router"); fDns = fact(L"DNS servers"); fMac = fact(L"Hardware address");
                    auto* u = Under(c); u->margin = Thick(64, 8, 12, 10);
                    if (noteFor == L"now") sw::Dim(u, note, 13);
                    if (ask == L"now") Confirm(u, L"Forget " + name + L"? This PC drops its password and leaves the network.", L"Yes, forget", name, [this, name] { ask.clear(); Forget(name); }, [this] { ask.clear(); RenderNow(); });
                    else {
                        auto* a = Acts(u);
                        if (ns.needsSignIn) Small(a, L"Open sign-in page", 0xE774, true, L"", [] { Launch(L"http://www.msftconnecttest.com/redirect"); });
                        Small(a, L"Copy details", 0xE8C8, false, L"", [this] { Copy(); });
                        Small(a, L"Disconnect", 0xE711, false, name, [this] { Net().disconnect(); });
                        Small(a, L"Forget", 0xE74D, false, name, [this] { ask = L"now"; RenderNow(); });
                    }
                }
            }
        }
        if (state && !g_cache->link.Stuck()) state->Set(!con ? ws(L"Pick a network below.") : ns.status);
        if (!fSignal) return;
        auto put = [have](Label* v, const ws& s) { v->Set(!s.empty() ? s : have ? ws(kDash) : ws(L"\u2026")); };
        put(fSignal, have && l.connected ? Fmt(L"%d%%", l.signal) : ws()); put(fSec, l.security); put(fBand, l.band); put(fSpeed, l.speed);
        put(fIp, !l.ip.empty() ? l.ip : ns.ip); put(fGate, l.gateway); put(fDns, l.dns); put(fMac, l.mac);
    }
    void Copy() {
        const WifiLink& l = g_cache->link.last; ws t;
        auto add = [&](const wchar_t* k, const ws& v) { if (!v.empty()) t += ws(k) + L": " + v + L"\r\n"; };
        add(L"Network", l.ssid); if (l.connected) add(L"Signal", Fmt(L"%d%%", l.signal)); add(L"Security", l.security); add(L"Band", l.band); add(L"Link speed", l.speed);
        add(L"IP address", l.ip); add(L"Router", l.gateway); add(L"DNS servers", l.dns); add(L"Hardware address", l.mac);
        Net().copy(t); noteFor = L"now"; note = L"Copied."; RenderNow(); Later(2500, [this] { if (noteFor == L"now") { noteFor.clear(); RenderNow(); } });
    }
    void Forget(const ws& name) {
        GUARD Net().forget(name, [this, w_, name] { IFALIVE for (auto& n : nets) if (n.ssid == name) n.saved = n.connected = false; if (openSaved == name) { openSaved.clear(); shownKey.clear(); } ReadSaved(); ReadNow(); RenderNear(); });
        RenderNow(); RenderSaved();
    }

    // ---- networks nearby
    void RenderNear() {
        bool on = On(); const WifiLink& l = g_cache->link.last;
        std::vector<WifiNet> v; for (auto& n : nets) if (!n.connected && !(g_cache->link.have && l.connected && n.ssid == l.ssid)) v.push_back(n);
        ws sig = Fmt(L"%d%d", (int)on, (int)access) + open + L"|" + busy + L"|" + noteFor + L"|" + note + L"|" + (g_cache->scanned || !v.empty() ? L"s" : L"");
        if (open.empty()) for (auto& n : v) sig += n.ssid + Fmt(L",%d%d%d;", n.bars, (int)n.saved, (int)n.secured);   // while a password is being typed, the list stays as it is
        if (sig == nearSig) return;
        nearSig = sig; if (pwd) typed = pwd->text; if (user) typedUser = user->text;
        bool hadFocus = wnd && pwd && wnd->focus == pwd, userFocus = wnd && user && wnd->focus == user;
        nearBox->Clear(); pwd = user = nullptr; scanText = nullptr;
        if (!on) return;
        auto* c = sw::Card(nearBox, L"Networks nearby");
        {
            auto* r = MkBox(c, Lay::H); r->pad = Thick(12, 8, 14, 8); r->gap = 10;
            scanText = sw::Dim(r, scanning ? L"Looking\u2026" : L"", 13); scanText->star = 1; scanText->va = Al::Center;
            Small(r, L"Scan again", 0xE72C, false, L"", [this] { Scan(true); });
        }
        if (!access) {
            Note(c, L"Windows blocked the network list. Allow desktop apps to use your location, then scan again.");
            auto* u = Under(c); Small(Acts(u), L"Open location settings", 0xE707, false, L"", [] { Launch(L"ms-settings:privacy-location"); }); return;
        }
        if (v.empty()) Note(c, g_cache->scanned ? L"No other networks nearby." : L"Looking for networks\u2026");
        for (auto& n : v) {
            ws ssid = n.ssid; WifiNet net = n;
            Item it = MkItem(c, n.secured ? 0xE72E : 0xE701, ssid, (n.saved ? ws(L"Saved · ") : ws()) + Strength(n.bars) + (n.band.empty() ? L"" : L" · " + n.band) + L" · " + n.security);
            if (busy == ssid) { auto* d = sw::Dim(it.side, L"Connecting\u2026", 13); d->va = Al::Center; }
            else if (open != ssid) Small(it.side, L"Connect", 0, false, ssid, [this, net] { Tap(net); });
            if (noteFor == ssid && open != ssid) { auto* u = Under(c); sw::Dim(u, note, 13); }
            if (open == ssid && busy != ssid) {
                auto* u = Under(c);
                if (n.enterprise) { user = Field(u, L"User name", false); user->SetText(typedUser, false); }
                pwd = Field(u, L"Password", true); pwd->SetText(typed, false); bool ent = n.enterprise;
                pwd->onEnter = [this, ssid, ent] { Later(0, [this, ssid, ent] { Join(ssid, ent); }); };
                if (noteFor == ssid) sw::Dim(u, note, 13);
                auto* a = Acts(u); Small(a, L"Join", 0xE71B, true, ssid, [this, ssid, ent] { Join(ssid, ent); });
                Small(a, L"Cancel", 0, false, ssid, [this] { open.clear(); noteFor.clear(); typed.clear(); typedUser.clear(); pwd = user = nullptr; RenderNear(); });
            }
        }
        if (wnd && (hadFocus || userFocus)) wnd->SetFocus(userFocus && user ? user : pwd);
    }
    void Tap(const WifiNet& n) {
        if (!busy.empty()) return;
        if (n.secured && !n.saved) { open = n.ssid; noteFor.clear(); typed.clear(); typedUser.clear(); pwd = user = nullptr; RenderNear(); if (wnd) wnd->SetFocus(user ? user : pwd); }
        else Go(n.ssid, L"", L"", false);
    }
    void Join(const ws& ssid, bool ent) {
        if (!busy.empty() || !pwd) return; ws pass = pwd->text, who = user ? Trim(user->text) : ws();
        if (pass.empty() || (ent && who.empty())) { noteFor = ssid; note = ent ? L"Type your user name and password." : L"Type the password."; RenderNear(); return; }
        typed = pass; typedUser = who; Go(ssid, pass, who, true);
    }
    void Go(const ws& ssid, const ws& pass, const ws& who, bool usePass) {
        busy = ssid; noteFor.clear(); pwd = user = nullptr; RenderNear(); GUARD
        Net().connect(ssid, pass, who, usePass, [this, w_, ssid, usePass](ws err) {
            IFALIVE busy.clear();
            if (err.empty()) { open.clear(); typed.clear(); typedUser.clear(); for (auto& n : nets) n.connected = n.ssid == ssid; ReadNow(); ReadSaved(); }
            else if (err == L"password") { open = ssid; noteFor = ssid; note = usePass ? L"That password didn't work. Try again." : L"Windows couldn't sign in with what it saved. Type the password again."; }
            else { open.clear(); noteFor = ssid; note = err; Later(6000, [this, ssid] { if (noteFor == ssid && open != ssid) { noteFor.clear(); RenderNear(); } }); }
            RenderNear();
        });
    }

    // ---- a hidden network: its own box, built only when opened or closed, so nothing typed is ever lost
    void RenderHidden() {
        hiddenBox->Clear(); hName = hPass = nullptr; hPassBox = nullptr; hErr = nullptr; hJoin = nullptr;
        auto* c = sw::Card(hiddenBox, L"Hidden network");
        Item it = MkItem(c, 0xE710, L"Join a hidden network", L"One that doesn't show its name in the list.");
        auto flip = [this] { hidden = !hidden; if (hidden) { hSec = 1; hAuto = true; } RenderHidden(); if (hidden && wnd && hName) wnd->SetFocus(hName); };
        More(it.side, hidden, L"hidden network", flip); it.row->hit = true; it.row->onClick = flip;
        if (!hidden) return;
        auto* u = Under(c);
        hName = Field(u, L"Network name", false);
        sw::Dim(u, L"Security", 12);
        dm::Strip(u, {L"None", L"WPA2", L"WPA3"}, hSec, 3, [this](int i) { hSec = i; if (hPassBox) hPassBox->Show(i != 0); });
        hPass = Field(u, L"Network password", true, &hPassBox); hPassBox->visible = hSec != 0;
        hPass->onEnter = hName->onEnter = [this] { Later(0, [this] { JoinHidden(); }); };
        {
            auto* r = MkBox(u, Lay::H); r->gap = 10; auto* t = r->Add(new Toggle()); Put(t, hAuto); t->accName = L"Connect automatically (hidden)"; t->onChange = [this](bool v) { hAuto = v; }; t->va = Al::Center;
            auto* d = sw::Dim(r, L"Connect automatically", 13); d->va = Al::Center;
        }
        hErr = sw::Dim(u, L"", 13); hErr->visible = false;
        hJoin = Small(Acts(u), L"Join", 0xE71B, true, L"hidden network", [this] { JoinHidden(); });
        sw::Dim(u, L"Work and school networks that need a certificate are added in Windows.", 12);
    }
    void Say(const ws& t) { if (hErr) { hErr->Set(t); hErr->Show(!t.empty()); } }
    void JoinHidden() {
        if (hBusy || !hName) return;
        HiddenNet h; h.name = hName->text; h.security = hSec; h.pass = hSec && hPass ? hPass->text : ws(); h.autoJoin = hAuto;
        if (ws why = HiddenProblem(h); !why.empty()) { Say(why); return; }
        hBusy = true; Say(L"Joining\u2026"); GUARD auto add = Net().addHidden;
        Run<ws>([add, h] { return add(h); }, [this, w_, name = h.name](ws err) {
            if (!err.empty()) { IFALIVE hBusy = false; Say(err); return; }
            Net().connect(name, L"", L"", false, [this, w_, name](ws res) {   // joins even if the page was left meanwhile
                if (res == L"password") Net().forget(name, [this, w_] { IFALIVE ReadSaved(); });   // the profile is one we just wrote: a wrong one is not left behind
                IFALIVE hBusy = false;
                if (res.empty()) { hidden = false; RenderHidden(); ReadNow(); ReadSaved(); return; }
                if (res == L"password") { Say(L"That password didn't work."); return; }
                Say(L"Saved, but Windows couldn't join it just now. Check the name and that you are in range."); ReadSaved();
            });
        });
    }

    // ---- saved networks
    void RenderSaved() {
        const auto& v = g_cache->saved.last; bool have = g_cache->saved.have;
        ws sig = Fmt(L"%d", (int)have) + openSaved + L"|" + ask + L"|" + shownKey + L"|" + keyNote + L"|" + (g_cache->saved.Stuck() ? L"stuck" : L"");
        for (auto& s : v) sig += s.name + Fmt(L",%d%d%d;", (int)s.autoJoin, (int)s.canChange, (int)s.open);
        if (sig == savedSig) return;
        savedSig = sig; savedBox->Clear();
        auto* c = sw::Card(savedBox, L"Saved networks");
        if (!have) { Note(c, g_cache->saved.Stuck() ? L"Windows isn't answering." : L"Reading\u2026"); return; }
        if (v.empty()) Note(c, L"This PC hasn't saved any network.");
        for (auto& s : v) {
            ws name = s.name; bool exp = openSaved == name;
            Item it = MkItem(c, 0xE701, name, s.autoJoin ? L"Connects automatically" : L"Connects when you choose it");
            auto flip = [this, name] { openSaved = openSaved == name ? ws() : name; ask.clear(); shownKey.clear(); keyNote.clear(); RenderSaved(); };
            More(it.side, exp, name, flip); it.row->hit = true; it.row->onClick = flip;
            if (!exp) continue;
            auto* u = Under(c);
            {
                auto* r = MkBox(u, Lay::H); r->gap = 10; auto* t = r->Add(new Toggle()); Put(t, s.autoJoin); t->va = Al::Center; t->accName = L"Connect automatically " + name; t->enabled = s.canChange; t->opacity = s.canChange ? 1.f : 0.5f;
                t->onChange = [this, name](bool on) { Later(0, [this, name, on] { SetAuto(name, on); }); };
                auto* d = sw::Dim(r, s.canChange ? L"Connect automatically" : L"Connect automatically (only an administrator can change this one)", 13); d->va = Al::Center; d->star = 1;
            }
            if (!shownKey.empty()) { auto* r = MkBox(u, Lay::H); r->gap = 10; auto* d = sw::Dim(r, L"Password:", 13); d->va = Al::Center; auto* k = MkLabel(r, shownKey, FText(15, 600)); k->va = Al::Center; k->star = 1; k->wrap = true; }
            if (!keyNote.empty()) sw::Dim(u, keyNote, 13);
            if (ask == name) Confirm(u, L"Forget " + name + L"? This PC drops its password.", L"Yes, forget", name, [this, name] { ask.clear(); openSaved.clear(); shownKey.clear(); Forget(name); }, [this] { ask.clear(); RenderSaved(); });
            else {
                auto* a = Acts(u);
                if (!s.open) Small(a, shownKey.empty() ? L"Show password" : L"Hide password", shownKey.empty() ? 0xE7B3 : 0xED1A, false, name, [this, name] { Reveal(name); });
                Small(a, L"Forget", 0xE74D, false, L"saved " + name, [this, name] { ask = name; shownKey.clear(); RenderSaved(); });
            }
        }
    }
    void SetAuto(const ws& name, bool on) {
        GUARD auto set = Net().setAuto;
        Run<ws>([set, name, on] { return set(name, on); }, [this, w_, name, on](ws err) { if (err.empty()) for (auto& s : g_cache->saved.last) if (s.name == name) s.autoJoin = on;   // or the rebuild below draws the old value for a moment
            IFALIVE if (openSaved == name) keyNote = err; savedSig = L"?"; ReadSaved(); RenderSaved(); });
    }
    void Reveal(const ws& name) {
        if (!shownKey.empty()) { shownKey.clear(); RenderSaved(); return; }
        GUARD auto read = Net().password;
        Run<std::pair<ws, ws>>([read, name] { return read(name); }, [this, w_, name](std::pair<ws, ws> r) { IFALIVE if (openSaved != name) return; shownKey = r.first; keyNote = r.second; RenderSaved(); });
    }
};

// ================================================================ Bluetooth
struct BtPg : Page {
    Toggle* tg = nullptr; View *addBox = nullptr, *pairedBox = nullptr; uint64_t holdSwitch = 0;
    std::vector<BtDev> devs, found, cache; std::set<ws> paired; bool listed = false, searching = false, searched = false;
    std::map<ws, ws> note; std::map<ws, std::pair<bool, uint64_t>> waiting;   // waiting: connect / disconnect asked, until when
    ws open, ask, addSig = L"?", pairedSig = L"?";

    bool On() const { return Net().state().btOn; }
    void Build() {
        NetState ns = Net().state();
        sw::Head(this, 0xE702, L"Bluetooth", L"Your paired devices, and adding new ones.");
        auto* c = sw::Card(this, L"");
        tg = SwitchRow(c, 0xE702, L"Bluetooth", ns.btPresent ? L"" : L"This PC has no Bluetooth turned on in Windows.", ns.btOn, [this](bool on) { holdSwitch = Now() + 4000; Net().setBt(on); });
        addBox = MkBox(this, Lay::V); pairedBox = MkBox(this, Lay::V);
        devs = cache = Net().btCached();
        Render();
        ReadList(); Start(1000);
    }
    void ReadList() {
        GUARD
        Net().btList([this, w_](std::vector<BtDev> v) { IFALIVE devs = v; listed = true; Settle(); ReadInfo(); Render(); });
        ReadInfo();
    }
    void ReadInfo() {
        if (devs.empty()) return; GUARD auto info = Net().btInfo; auto v = devs;
        g_cache->bt.Get([info, v] { return info(v); }, [this, w_](const std::vector<BtInfo>&) { IFALIVE Render(); });
    }
    void Settle() {   // a connect or disconnect that has happened, or given up
        for (auto it = waiting.begin(); it != waiting.end();) {
            ws id = it->first; bool want = it->second.first, done = false; for (auto& d : devs) if (d.id == id && d.connected == want) done = true;
            if (done) { note.erase(id); it = waiting.erase(it); }
            else if (Now() > it->second.second) { if (want) Tell(id, L"Couldn't connect · is it on and nearby?"); else note.erase(id); it = waiting.erase(it); }
            else ++it;
        }
    }
    void Tell(const ws& id, const ws& text) { note[id] = text; Later(5000, [this, id, text] { if (note.count(id) && note[id] == text) { note.erase(id); Render(); } }); }
    void Tick(int n) override {
        NetState ns = Net().state();
        if (Now() > holdSwitch && tg->on != ns.btOn) { tg->Set(ns.btOn); tg->Invalidate(); ReadList(); }
        auto v = Net().btCached();   // taken only when Windows' list itself changes: it lags behind what this page knows (a removed device came back for a moment)
        bool same = v.size() == cache.size(); for (size_t i = 0; same && i < v.size(); i++) same = v[i].id == cache[i].id && v[i].connected == cache[i].connected && v[i].battery == cache[i].battery && v[i].name == cache[i].name;
        if (!same) { cache = v; if (!v.empty()) { devs = v; ReadInfo(); } }
        if (!waiting.empty()) ReadList(); else if (n % 10 == 0) ReadList();
        Settle(); Render();
    }
    const BtInfo* Info(const ws& id) const { for (auto& i : g_cache->bt.last) if (i.id == id) return &i; return nullptr; }
    void Render() { RenderPaired(); RenderAdd(); }
    bool Busy() const override { for (auto& [id, n] : note) if (n == L"Pairing\u2026") return true; return false; }

    void RenderAdd() {
        bool on = On(); ws sig = Fmt(L"%d%d%d|", (int)on, (int)searching, (int)searched); for (auto& d : found) sig += d.id + (note.count(d.id) ? note[d.id] : ws()) + L";";
        if (sig == addSig) return;
        addSig = sig; addBox->Clear();
        if (!on) return;
        auto* c = sw::Card(addBox, L"Add a device");
        Item it = MkItem(c, 0xE710, L"Look for new devices", searching ? L"Looking\u2026 put the device in pairing mode." : searched && found.empty() && paired.empty() ? L"Nothing found. Put the device in pairing mode and scan again." : L"Put the device in pairing mode, then scan.");
        if (!searching) Small(it.side, L"Scan", 0xE721, true, L"", [this] { Search(); });
        for (auto& d : found) {
            BtDev dev = d; bool busy = note.count(d.id) && note[d.id] == L"Pairing\u2026";
            Item f = MkItem(c, 0xE702, d.name, note.count(d.id) ? note[d.id] : ws(L"Not paired"));
            if (!busy) Small(f.side, L"Pair", 0, false, d.name, [this, dev] { Pair(dev); });
        }
    }
    void Search() {
        if (searching || !On()) return; searching = true; searched = true; found.clear(); paired.clear(); RenderAdd(); GUARD
        Net().btFind([this, w_](std::vector<BtDev> v, bool done) { IFALIVE if (done) searching = false; found = v; std::erase_if(found, [&](const BtDev& x) { return paired.count(x.id) > 0; }); RenderAdd(); });
    }
    void Pair(const BtDev& d) {
        ws id = d.id; if (note.count(id) && note[id] == L"Pairing\u2026") return; note[id] = L"Pairing\u2026"; RenderAdd(); GUARD
        Net().btPair(id, [this, w_, id](int r) {
            IFALIVE note.erase(id);
            if (r == 0) { paired.insert(id); std::erase_if(found, [&](const BtDev& x) { return x.id == id; }); ReadList(); }
            else Tell(id, r == 1 ? L"Pairing was cancelled" : L"Couldn't pair · put it in pairing mode and try again");
            RenderAdd();
        });
    }

    void RenderPaired() {
        bool on = On(); bool stuck = !listed && Ms() > 8000;
        ws sig = Fmt(L"%d%d%d|", (int)on, (int)listed, (int)stuck) + open + L"|" + ask + L"|";
        for (auto& d : devs) { const BtInfo* i = Info(d.id); sig += d.id + d.name + Fmt(L",%d,%d,", (int)d.connected, d.battery) + (i ? i->kind + i->lastUsed : ws()) + (note.count(d.id) ? note[d.id] : ws()) + L";"; }
        if (sig == pairedSig) return;
        pairedSig = sig; pairedBox->Clear();
        if (!on) return;
        auto* c = sw::Card(pairedBox, L"Paired devices");
        if (devs.empty()) { Note(c, listed ? L"No paired devices yet." : stuck ? L"Windows isn't answering." : L"Reading\u2026"); return; }
        for (auto& d : devs) {
            BtDev dev = d; ws id = d.id; const BtInfo* i = Info(id); bool exp = open == id;
            ws status = d.connected ? (d.battery >= 0 ? Fmt(L"Connected · %d%% battery", d.battery) : ws(L"Connected")) : ws(L"Not connected");
            if (note.count(id)) status = note[id];
            Item it = MkItem(c, i ? i->glyph : (wchar_t)0xE702, d.name, (i && !note.count(id) ? i->kind + L" · " : ws()) + status);
            if (i && i->audio && !waiting.count(id) && !note.count(id)) {
                if (d.connected) Small(it.side, L"Disconnect", 0, false, d.name, [this, id] { Ask(id, false); });
                else Small(it.side, L"Connect", 0, false, d.name, [this, id] { Ask(id, true); });
            }
            auto flip = [this, id] { open = open == id ? ws() : id; ask.clear(); RenderPaired(); };
            More(it.side, exp, d.name, flip); it.row->hit = true; it.row->onClick = flip;   // the row only opens details: a stray tap never connects
            if (!exp) continue;
            auto* u = Under(c);
            auto fact = [&](const wchar_t* k, const ws& v) { auto* r = MkBox(u, Lay::H); auto* n = sw::Dim(r, k, 13); n->fw = 160; auto* l = MkLabel(r, v.empty() ? ws(kDash) : v, FText(13.5f)); l->star = 1; l->wrap = true; };
            fact(L"Type", i ? i->kind : ws());
            fact(L"Status", d.connected ? L"Connected" : L"Not connected");
            fact(L"Battery", d.battery >= 0 ? Fmt(L"%d%%", d.battery) : ws(d.connected ? L"This device doesn't report it" : L""));
            fact(L"Address", i ? i->address : ws());
            if (i && !i->lastUsed.empty()) fact(L"Last connected", i->lastUsed);
            if (i && !i->audio) sw::Dim(u, L"This kind of device connects by itself when it is switched on and nearby.", 12);
            if (ask == id) Confirm(u, L"Remove " + d.name + L"? You would have to pair it again.", L"Yes, remove", d.name, [this, dev] { ask.clear(); Remove(dev); }, [this] { ask.clear(); RenderPaired(); });
            else Small(Acts(u), L"Remove device", 0xE74D, false, d.name, [this, id] { ask = id; RenderPaired(); });
        }
    }
    void Ask(const ws& id, bool connect) {
        note[id] = connect ? L"Connecting\u2026" : L"Disconnecting\u2026"; RenderPaired(); GUARD
        Net().btConnect(id, connect, [this, w_, id, connect](int r) {
            IFALIVE
            if (r == 0) { waiting[id] = {connect, Now() + 10000}; ReadList(); return; }
            Tell(id, r == 1 ? L"Nothing to do here · it connects by itself" : connect ? L"Couldn't connect · is it on and nearby?" : L"Couldn't disconnect"); RenderPaired();
        });
    }
    void Remove(const BtDev& d) {
        ws id = d.id; note[id] = L"Removing\u2026"; RenderPaired(); GUARD
        Net().btRemove(d, [this, w_, id](bool ok) {
            IFALIVE note.erase(id);
            if (ok) { std::erase_if(devs, [&](const BtDev& x) { return x.id == id; }); open.clear(); ReadList(); }
            else Tell(id, L"Windows wouldn't remove it");
            RenderPaired();
        });
    }
};
}

bool NetPagesBusy(View* v) {
    if (auto* p = dynamic_cast<Page*>(v); p && p->Busy()) return true;
    for (auto* k : v->kids) if (NetPagesBusy(k)) return true;
    return false;
}
void PageWifi(View* col) { col->Add(new WifiPg())->Build(); }
void PageBluetooth(View* col) { col->Add(new BtPg())->Build(); }

// ================================================================ self-test: the pages against pretend networks and devices
namespace {
View* FindBy(View* v, const ws& name) {
    if (!v || !v->visible) return nullptr;
    if (v->accName == name && (v->onClick || dynamic_cast<Toggle*>(v) || dynamic_cast<TextBox*>(v))) return v;
    for (auto* k : v->kids) if (View* f = FindBy(k, name)) return f;
    return nullptr;
}
bool HasText(View* v, const ws& text) {
    if (!v || !v->visible) return false;
    if (auto* l = dynamic_cast<Label*>(v)) if (l->text == text) return true;
    for (auto* k : v->kids) if (HasText(k, text)) return true;
    return false;
}
void Pump(int ms) {
    uint64_t end = Now() + ms; MSG m;
    for (;;) { while (PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&m); DispatchMessageW(&m); } if (Now() >= end) return; MsgWaitForMultipleObjects(0, nullptr, FALSE, 10, QS_ALLINPUT); }
}
struct Fake {
    std::vector<ws> calls; NetState ns; std::vector<WifiNet> nets; std::vector<WifiSaved> saved; std::vector<BtDev> bt; std::vector<BtInfo> info;
    ws connectAnswer; bool slow = false;
    int freshScans = 0, savedDelay = 0, addDelay = 0, pairAnswer = 2; bool lag = false, findSlow = false; std::vector<BtDev> stale; std::function<void(std::vector<BtDev>, bool)> findCb;
    static BtDev Dev(const wchar_t* name, const wchar_t* id, bool con, int batt) { BtDev d; d.name = name; d.id = id; d.connected = con; d.battery = batt; d.ids = {id}; return d; }
    Fake() {
        ns.kind = NetState::WiFi; ns.wifiOn = ns.btOn = ns.wifiPresent = ns.btPresent = ns.internet = true; ns.name = L"Home Demo"; ns.status = L"Connected"; ns.ip = L"192.168.1.20";
        auto net = [](const wchar_t* n, int bars, bool sec, bool saved, bool con) { WifiNet w; w.ssid = n; w.bars = bars; w.pct = bars * 24; w.secured = sec; w.saved = saved; w.connected = con; w.band = L"5 GHz"; w.security = sec ? L"WPA2" : L"Open"; return w; };
        nets = {net(L"Home Demo", 4, true, true, true), net(L"Cafe Demo", 3, true, false, false), net(L"Library Demo", 2, false, false, false)};
        saved = {{L"Home Demo", true, true, false}, {L"Office Demo", false, true, false}};
        bt = {Dev(L"Demo Headphones", L"bt-head", true, 80), Dev(L"Demo Speaker", L"bt-spk", false, -1), Dev(L"Demo Mouse", L"bt-mouse", false, -1)};
        info = {{L"bt-head", L"Headset", L"00:11:22:33:44:55", L"23 Dec 2026", 0xE7F6, true}, {L"bt-spk", L"Speaker", L"00:11:22:33:44:66", L"", 0xE7F5, true}, {L"bt-mouse", L"Mouse", L"00:11:22:33:44:77", L"", 0xE962, false}};
    }
    NetSource Source() {
        NetSource s; Fake* f = this;
        s.state = [f] { return f->ns; }; s.lastScan = [f] { return f->nets; }; s.btCached = [f] { return f->lag ? f->stale : f->bt; };
        s.link = [f] { if (f->slow) Sleep(600); WifiLink l; l.connected = true; l.ssid = f->ns.name; l.signal = 92; l.security = L"WPA2"; l.band = L"5 GHz"; l.speed = L"866 / 866 Mbps (receive / send)"; l.ip = L"192.168.1.20"; l.gateway = L"192.168.1.1"; l.dns = L"192.168.1.1, 1.1.1.1"; l.mac = L"00:11:22:33:44:88"; return l; };
        s.saved = [f] { auto v = f->saved; if (f->savedDelay) Sleep(f->savedDelay); return v; }; s.btInfo = [f](std::vector<BtDev>) { return f->info; };
        s.setAuto = [f](ws n, bool a) { f->calls.push_back(L"auto " + n + (a ? L" on" : L" off")); for (auto& x : f->saved) if (x.name == n) x.autoJoin = a; return ws(); };
        s.password = [f](ws n) { f->calls.push_back(L"password " + n); return std::pair<ws, ws>{L"demo-password", L""}; };
        s.addHidden = [f](HiddenNet h) { f->calls.push_back(L"hidden " + h.name + Fmt(L" %d %d", h.security, (int)h.autoJoin)); if (f->addDelay) Sleep(f->addDelay); return ws(); };
        s.setWifi = [f](bool on) { f->calls.push_back(on ? L"wifi on" : L"wifi off"); f->ns.wifiOn = on; };
        s.setBt = [f](bool on) { f->calls.push_back(on ? L"bt on" : L"bt off"); f->ns.btOn = on; };
        s.scan = [f](bool fresh, std::function<void(bool, std::vector<WifiNet>)> cb) { f->freshScans += fresh; UiPost([f, cb] { cb(true, f->nets); }); };
        s.connect = [f](ws n, ws pass, ws, bool usePass, std::function<void(ws)> cb) { f->calls.push_back(L"connect " + n + (usePass ? L" with " + pass : L" saved")); UiPost([f, cb] { cb(f->connectAnswer); }); };
        s.disconnect = [f] { f->calls.push_back(L"disconnect"); };
        s.forget = [f](ws n, std::function<void()> cb) { f->calls.push_back(L"forget " + n); std::erase_if(f->saved, [&](const WifiSaved& x) { return x.name == n; }); UiPost(cb); };
        s.btList = [f](std::function<void(std::vector<BtDev>)> cb) { if (f->lag) return; UiPost([f, cb] { cb(f->bt); }); };
        s.btConnect = [f](ws id, bool on, std::function<void(int)> cb) { f->calls.push_back(ws(on ? L"bt connect " : L"bt disconnect ") + id); for (auto& d : f->bt) if (d.id == id) d.connected = on; UiPost([cb] { cb(0); }); };
        s.btRemove = [f](BtDev d, std::function<void(bool)> cb) { f->calls.push_back(L"bt remove " + d.id); std::erase_if(f->bt, [&](const BtDev& x) { return x.id == d.id; }); UiPost([cb] { cb(true); }); };
        s.btFind = [f](std::function<void(std::vector<BtDev>, bool)> cb) { f->calls.push_back(L"bt scan"); f->findCb = cb; bool done = !f->findSlow; UiPost([cb, done] { cb({Dev(L"Demo Keyboard", L"bt-new", false, -1)}, done); }); };
        s.btPair = [f](ws id, std::function<void(int)> cb) { f->calls.push_back(L"bt pair " + id); if (!f->pairAnswer) f->bt.push_back(Dev(L"Demo Keyboard", L"bt-new", false, -1)); int r = f->pairAnswer; UiPost([cb, r] { cb(r); }); };
        s.copy = [f](ws t) { f->calls.push_back(L"copy " + Fmt(L"%d", (int)std::count(t.begin(), t.end(), L'\n'))); };
        return s;
    }
};
}

bool NetPagesSelfTest(ws& detail) {
    ws bad; auto need = [&](bool ok, const wchar_t* what) { if (!ok) bad += ws(what) + L"; "; };
    {   // the pure parts
        ws x = L"<p><name>A&amp;B</name><connectionMode>auto</connectionMode><autoSwitch>false</autoSwitch></p>";
        need(ProfileTag(x, L"name") == L"A&B" && ProfileTag(x, L"missing").empty(), L"profile tag");
        ws m = ProfileWithAuto(x, false), a = ProfileWithAuto(m, true);
        need(ProfileTag(m, L"connectionMode") == L"manual" && m.find(L"autoSwitch") == ws::npos && ProfileTag(a, L"connectionMode") == L"auto", L"auto-connect rewrite");
        HiddenNet h; h.name = L"a<b"; h.pass = L"p&ssword1";
        ws hx = HiddenProfileXml(h); need(HiddenProblem(h).empty() && ProfileTag(hx, L"name") == L"a<b" && ProfileTag(hx, L"keyMaterial") == L"p&ssword1" && hx.find(L"a<b") == ws::npos && ProfileTag(hx, L"nonBroadcast") == L"true" && ProfileTag(hx, L"authentication") == L"WPA2PSK", L"hidden profile");
        h.security = 0; need(HiddenProfileXml(h).find(L"sharedKey") == ws::npos && ProfileTag(HiddenProfileXml(h), L"authentication") == L"open", L"hidden open profile");
        h.security = 1; h.pass = L"short"; need(!HiddenProblem(h).empty(), L"short password"); h.pass = ws(64, L'g'); need(!HiddenProblem(h).empty(), L"64 non-hex"); h.pass = ws(64, L'a'); need(HiddenProblem(h).empty(), L"64 hex");
        h.name = ws(33, L'n'); need(!HiddenProblem(h).empty(), L"long name"); h.name.clear(); need(!HiddenProblem(h).empty(), L"no name");
        need(BandText(2437000) == L"2.4 GHz" && BandText(5180000) == L"5 GHz" && BandText(5955000) == L"6 GHz" && BandText(0).empty(), L"band");
        BtInfo head = BtKindOf(0x240404, 0, 0, L"x"), mouse = BtKindOf(0x000580, 0, 0, L"x"), keys = BtKindOf(0, 15, 1, L"x"), odd = BtKindOf(0, 0, 0, L"x");
        need(head.audio && head.kind == L"Headset" && !mouse.audio && mouse.kind == L"Mouse" && keys.kind == L"Keyboard" && odd.kind == L"Bluetooth device" && !odd.audio, L"device kinds");
    }
    static Fake* f = new Fake();   // workers hold it
    NetSource keep = Net(); Net() = f->Source(); Cache* keepCache = g_cache; g_cache = new Cache();
    sw::Offscreen(true); f->slow = true;
    uint64_t t0 = Now(); OpenNetSettings(false); int openMs = (int)(Now() - t0);
    auto page = [] { return sw::Page(); };
    auto click = [&](const ws& name) { View* v = FindBy(page(), name); if (!v || !v->onClick) { bad += L"no button: " + name + L"; "; return; } auto fn = v->onClick; fn(); Pump(120); };
    auto called = [&](const ws& c) { return std::find(f->calls.begin(), f->calls.end(), c) != f->calls.end(); };
    auto type = [&](const ws& field, const ws& text) { auto* t = dynamic_cast<TextBox*>(FindBy(page(), field)); if (!t) { bad += L"no field: " + field + L"; "; return; } t->SetText(text); };

    // Wi-Fi: built at once from what is known, details filled in without waiting for them
    need(sw::Window() && sw::Window()->hwnd, L"window");
    need(openMs < 500 && HasText(page(), L"Home Demo") && HasText(page(), L"Cafe Demo") && HasText(page(), L"\u2026") && !HasText(page(), L"192.168.1.1"), L"page shows before the details are read");
    Pump(900); f->slow = false;
    need(HasText(page(), L"192.168.1.1") && HasText(page(), L"92%") && HasText(page(), L"Office Demo"), L"details filled in");
    need(f->calls.empty(), L"opening the page changes nothing");
    click(L"Copy details"); need(called(L"copy 9"), L"copy");
    click(L"Forget Home Demo"); need(!called(L"forget Home Demo"), L"forget asks first"); click(L"Cancel Home Demo"); need(!called(L"forget Home Demo"), L"cancel");
    click(L"Connect Cafe Demo"); need(f->calls.size() == 1 && FindBy(page(), L"Password"), L"secured network asks for the password first");
    type(L"Password", L"typed-secret"); Pump(2300); { auto* t = dynamic_cast<TextBox*>(FindBy(page(), L"Password")); need(t && t->text == L"typed-secret", L"typing survives the refresh"); }

    f->connectAnswer = L"password"; click(L"Join Cafe Demo"); need(called(L"connect Cafe Demo with typed-secret") && HasText(page(), L"That password didn't work. Try again.") && FindBy(page(), L"Password"), L"wrong password comes back to the form");
    f->connectAnswer.clear(); click(L"Cancel Cafe Demo"); need(!FindBy(page(), L"Password"), L"cancel closes the form");
    click(L"Connect Library Demo"); need(called(L"connect Library Demo saved"), L"open network joins at once");
    click(L"More Office Demo"); click(L"Show password Office Demo"); Pump(200); need(called(L"password Office Demo") && HasText(page(), L"demo-password"), L"password shown when asked");

    click(L"Hide password Office Demo"); need(!HasText(page(), L"demo-password"), L"password hidden again");
    f->savedDelay = 500; if (auto* t = dynamic_cast<Toggle*>(FindBy(page(), L"Connect automatically Office Demo"))) { t->Set(true); t->onChange(true); Pump(200); } need(called(L"auto Office Demo on"), L"connect automatically");
    { auto* t = dynamic_cast<Toggle*>(FindBy(page(), L"Connect automatically Office Demo")); need(t && t->on, L"auto-connect switch doesn't flip back while Windows re-reads"); }
    Pump(900); f->savedDelay = 0;
    click(L"Forget saved Office Demo"); need(!called(L"forget Office Demo"), L"saved forget asks first"); click(L"Yes, forget Office Demo"); need(called(L"forget Office Demo") && !HasText(page(), L"Office Demo"), L"saved forget");
    click(L"More hidden network"); type(L"Network name", L"Secret Demo"); type(L"Network password", L"short"); click(L"Join hidden network"); need(!called(L"hidden Secret Demo 1 1"), L"short password refused");
    type(L"Network password", L"long-enough"); f->connectAnswer = L"password"; click(L"Join hidden network"); Pump(300);
    need(called(L"hidden Secret Demo 1 1") && called(L"connect Secret Demo saved") && called(L"forget Secret Demo") && HasText(page(), L"That password didn't work."), L"hidden join, wrong password leaves nothing behind");
    f->connectAnswer.clear(); click(L"Join hidden network"); Pump(300); need(!FindBy(page(), L"Network name"), L"hidden join closes when joined");
    f->addDelay = 400; click(L"More hidden network"); type(L"Network name", L"Leave Demo"); type(L"Network password", L"long-enough"); click(L"Join hidden network");
    need(NetPagesBusy(page()), L"joining counts as busy");
    OpenNetSettings(true); Pump(900); need(called(L"connect Leave Demo saved"), L"hidden join finishes after leaving the page"); f->addDelay = 0;
    // a search jump flashes the row; rebuilding that row while it flashes must not touch the old one
    for (auto& e : DeskSettingEntries()) if (e.title == L"Join a hidden network") SettingsOpenTarget(e.target);
    Pump(200); click(L"More hidden network"); Pump(2500); click(L"More hidden network");
    OpenNetSettings(false); Pump(500);
    click(L"Disconnect Home Demo"); need(called(L"disconnect"), L"disconnect");
    click(L"Wi-Fi"); need(called(L"wifi off"), L"wifi switch"); Pump(2300); need(!HasText(page(), L"Cafe Demo"), L"off hides the lists");
    { int before = f->freshScans; click(L"Wi-Fi"); Pump(2300); need(f->freshScans > before, L"turning Wi-Fi on scans again"); }

    // Bluetooth
    f->calls.clear(); t0 = Now(); OpenNetSettings(true); int btMs = (int)(Now() - t0);
    need(btMs < 500 && HasText(page(), L"Demo Headphones"), L"bluetooth page shows at once");
    Pump(400); need(f->calls.empty(), L"opening bluetooth changes nothing");
    need(FindBy(page(), L"Disconnect Demo Headphones") && FindBy(page(), L"Connect Demo Speaker") && !FindBy(page(), L"Connect Demo Mouse"), L"connect only where it works");
    click(L"More Demo Headphones"); need(HasText(page(), L"00:11:22:33:44:55") && f->calls.empty(), L"details, and the row itself never connects");
    click(L"Connect Demo Speaker"); need(called(L"bt connect bt-spk"), L"connect");
    click(L"Disconnect Demo Headphones"); need(called(L"bt disconnect bt-head"), L"disconnect headset");
    click(L"More Demo Mouse"); click(L"Remove device Demo Mouse"); need(!called(L"bt remove bt-mouse"), L"remove asks first");
    f->stale = f->bt; f->lag = true;
    click(L"Yes, remove Demo Mouse"); need(called(L"bt remove bt-mouse") && !HasText(page(), L"Demo Mouse"), L"remove");
    Pump(1300); need(!HasText(page(), L"Demo Mouse"), L"a removed device doesn't come back from the old list"); f->lag = false; Pump(1100);
    f->findSlow = true; click(L"Scan"); need(called(L"bt scan") && HasText(page(), L"Demo Keyboard"), L"scan");
    click(L"Pair Demo Keyboard"); need(called(L"bt pair bt-new") && HasText(page(), L"Couldn't pair · put it in pairing mode and try again"), L"pair");
    f->pairAnswer = 0; click(L"Pair Demo Keyboard"); if (f->findCb) f->findCb({Fake::Dev(L"Demo Keyboard", L"bt-new", false, -1)}, true); Pump(300);
    need(!FindBy(page(), L"Pair Demo Keyboard"), L"a device paired during the scan doesn't come back as new");
    need(!HasText(page(), L"Nothing found. Put the device in pairing mode and scan again."), L"no 'nothing found' after pairing");
    click(L"Bluetooth"); need(called(L"bt off"), L"bluetooth switch");
    // many saved networks (this PC has over 80): the page must still open at once
    f->ns.wifiOn = true; for (int i = 0; i < 82; i++) f->saved.push_back({Fmt(L"Saved Demo %02d", i), true, true, false});
    OpenNetSettings(false); Pump(300); uint64_t t1 = Now(); OpenNetSettings(true); OpenNetSettings(false); if (Wnd* w = sw::Window()) w->PaintNow(); int manyMs = (int)(Now() - t1);
    need(HasText(page(), L"Saved Demo 81") && manyMs < 500, L"many saved networks open at once");

    if (Wnd* w = sw::Window()) w->Destroy(); Pump(100);
    sw::Offscreen(false); Net() = keep; g_cache = keepCache;
    detail = bad + Fmt(L"(wifi page open %d ms, bluetooth %d ms, 82 saved %d ms)", openMs, btMs, manyMs);
    return bad.empty();
}
