#include "pch.h"
#include "dmstyle.h"
#include "quick.h"
#include "bar.h"
#include "netpages.h"

// Quick Settings detail pages: Wi-Fi, Bluetooth, Sound (output devices, "also play", per-app volume and routing).
ws g_wifiPreview;   // --wifipreview <mode>: see quick.h
namespace {
struct Bars : View {      // four signal bars
    int n; D2D1_COLOR_F on, off; float s;
    Bars(int bars, D2D1_COLOR_F o, D2D1_COLOR_F f, float sc) : n(std::clamp(bars, 1, 4)), on(o), off(f), s(sc) { fw = (3.5f * 4 + 2 * 3) * sc; fh = 15 * sc; va = Al::Center; }
    void PaintContent(Gfx& g) override { for (int i = 0; i < 4; i++) { float h = (5 + i * 3.3f) * s, x = rc.l + i * (3.5f + 2) * s; g.FillC({x, rc.b - h, x + 3.5f * s, rc.b}, i < n ? on : off, 1.5f * s); } }
};
View* Bubble(View* parent, wchar_t glyph, Brush bg, D2D1_COLOR_F fg, float size) {
    auto* b = MkBox(parent); b->fw = b->fh = size; b->radius = size / 2; b->bg = bg; b->va = Al::Center; auto* g = MkGlyph(b, glyph, size * 0.42f, fg); g->ha = g->va = Al::Center; return b;
}
View* ClickCard(View* parent, std::function<void()> fn, bool highlight = false) {
    auto* c = Card(parent); c->hit = true; c->bgHover = SolidB(K::White, K::CardHover); c->onClick = std::move(fn);
    if (highlight) { c->bg = SolidB(K::Accent, 0x22); c->borderW = 1; c->border = Col(K::Accent, 0x70); }
    return c;
}
View* Skeleton(View* parent, int rows) {
    auto* p = MkBox(parent, Lay::V);
    for (int i = 0; i < rows; i++) {
        auto* c = Card(p); auto* r = MkBox(c, Lay::H); r->fh = 22; r->gap = 16;
        auto* a = MkBox(r); a->fw = 18; a->fh = 14; a->radius = 3; a->bg = SolidB(K::White, K::CardHover); a->va = Al::Center; a->margin = Thick(0, 0, 0, 0);
        auto* b = MkBox(r); b->fw = (float)(120 + i * 37 % 80); b->fh = 10; b->radius = 5; b->bg = SolidB(K::White, K::CardHover); b->va = Al::Center; b->ha = Al::Start;
    }
    return p;
}
View* Empty(View* parent, wchar_t glyph, const ws& title, const ws& sub) {
    auto* p = MkBox(parent, Lay::V); p->margin = Thick(0, 14); p->ha = Al::Center;
    auto* b = Bubble(p, glyph, SolidB(K::White, K::Card), Col(K::White, K::Dim), 54); b->ha = Al::Center;
    auto* t = MkLabel(p, title, FText(14, 600)); t->margin = Thick(0, 10, 0, 2); t->ha = Al::Center;
    auto* s = MkLabel(p, sub, FText(12), Col(K::White, K::Dim)); s->wrap = true; s->ta = TA::Center; s->maxW = 280; s->ha = Al::Center; return p;
}
ws Dots(const wchar_t* base, int step) { static const wchar_t* d[] = {L"", L".", L"..", L"..."}; return ws(base) + d[step % 4]; }   // "Connecting", "Connecting.", ... so the user can see it is working
View* Footer(View* parent) { auto* f = MkBox(parent, Lay::H); f->margin = Thick(0, 10, 0, 0); f->gap = 8; return f; }
View* MiniPill(View* parent, const ws& t, wchar_t glyph, bool accent, std::function<void()> fn) { auto* p = Pill(parent, t, glyph, accent, std::move(fn)); p->pad = Thick(10, 4, 11, 5); return p; }
void CloseAnd(const wchar_t* uri) { ClosePanels(); Launch(uri); }

struct PageBase : View {
    QuickPanel* q; std::shared_ptr<int> life = std::make_shared<int>(0);
    PageBase(QuickPanel* p) : q(p) { lay = Lay::V; pad = Thick(18, 16, 18, 14); }
    std::weak_ptr<int> Alive() { return life; }
};
#define GUARD auto w_ = Alive();
#define IFALIVE if (w_.expired()) return;

struct ConnectArt : View {   // the Wi-Fi mark in a soft disc: rings spread out and fade while connecting; a check and one burst when it worked; a warning and a shake when it did not
    int mode = 0; float pop = 1; uint64_t t0 = Now(), tDone = 0;
    ConnectArt() { fw = fh = 104; ha = Al::Center; }
    void Finish(int m) {
        mode = m; tDone = Now(); pop = 0.55f; Anim(this, &pop, 1.f, 380, Ease::CubicOut);
        if (m == 2) AnimFn(wnd, 420, Ease::Linear, [this](float t) { tx = sinf(t * 6.28318f * 2.5f) * 7.f * (1 - t); Invalidate(); }, [this] { tx = 0; Invalidate(); });
    }
    void PaintContent(Gfx& g) override {
        float cx = (rc.l + rc.r) / 2, cy = (rc.t + rc.b) / 2; double s = (double)(Now() - t0) / 1000.0;
        auto ring = [&](float ph) { float rad = 25 + ph * 25, a = (1 - ph) * (1 - ph) * 0x6E; g.Stroke({cx - rad, cy - rad, cx + rad, cy + rad}, Col(K::White, (int)a), rad, 1.6f); };
        if (mode == 0) for (int k = 0; k < 3; k++) ring(fmodf((float)(s / 2.4) + k / 3.f, 1.f));
        else { float ph = std::min(1.f, (float)((double)(Now() - tDone) / 900.0)); if (ph < 1.f) ring(ph); }
        float r = 25 * pop; g.Circle(cx, cy, r, Col(K::White, 0x40));
        g.Glyph(mode == 1 ? 0xE73E : mode == 2 ? 0xE7BA : 0xE701, {cx - r, cy - r, cx + r, cy + r}, 26 * pop, Col(K::White));
    }
};
struct Sweep : View {   // a thin track with a bright stretch running along it: "working on it", without pretending to know how far along it is
    uint64_t t0 = Now();
    Sweep() { fh = 4; }
    void PaintContent(Gfx& g) override {
        g.FillC(rc, Col(K::White, 0x30), 2);
        float w = rc.w() * 0.34f, ph = fmodf((float)((double)(Now() - t0) / 1500.0), 1.f), e = ph < 0.5f ? 2 * ph * ph : 1 - 2 * (1 - ph) * (1 - ph), x = rc.l - w + (rc.w() + w) * e;
        g.PushClip(rc, 2); g.FillC({x, rc.t, x + w, rc.b}, Col(K::White, 0xE6), 2); g.PopClip();
    }
};
Brush CardBlue() { return LinearB(0, 0, 1, 1, {{0, Col(0x3AA6F5)}, {1, Col(0x1B58C6)}}); }
Brush CardGreen() { return LinearB(0, 0, 1, 1, {{0, Col(0x3CC77A)}, {1, Col(0x1E8450)}}); }
Brush CardRed() { return LinearB(0, 0, 1, 1, {{0, Col(0xE5675F)}, {1, Col(0xA13A3A)}}); }

// ======================================================= Wi-Fi
struct WifiPage : PageBase {
    ws connecting, justConnected, formErr, savedPass, savedUser; bool askPass = false, askUser = false; uint64_t connStart = 0; int step = 0; Label* connLabel = nullptr;
    ConnectArt* art = nullptr; Sweep* sweep = nullptr; Label *connTop = nullptr, *connSub = nullptr; View *connCard = nullptr, *connActs = nullptr;   // connecting: the network being joined right now (the form stays put until the answer arrives)
    Label* netsLabel = nullptr; bool formUp = false;   // formUp: a password box is on screen, so a list arriving by itself must not rebuild under it
    View *hero, *list, *netsHead = nullptr; ws expanded; std::vector<WifiNet> nets; Toggle* tg = nullptr; TextBox *pwd = nullptr, *user = nullptr; Label* err = nullptr; View *pwdBox = nullptr, *userBox = nullptr, *pwdHint = nullptr, *userHint = nullptr, *btn = nullptr;
    WifiPage(QuickPanel* p) : PageBase(p) {
        auto* h = PageHeader(this, L"Wi-Fi", [p] { p->Back(); }, &tg); (void)h;
        tg->Set(NetSnap().wifiOn); tg->onChange = [this](bool on) { NetSetWifi(on); GUARD UiOnce(on ? 1500 : 200, [this, w_, on] { IFALIVE Load(on); }); };
        hero = MkBox(this, Lay::V);
        auto* head = MkBox(this, Lay::H); netsHead = head; auto* sl = SectionLabel(head, L"Available networks"); sl->star = 1; sl->va = Al::Center; netsLabel = sl;
        auto* rf = IconBtn(head, 0xE72C, 36, 13, [this] { Load(true, true); });   /* bigger: at 26 a finger often missed it */ rf->bg = Brush{}; rf->tip = L"Scan again";
        list = MkBox(this, Lay::V);
        auto* f = Footer(this); MiniPill(f, L"Wi-Fi settings", 0xE713, false, [] { OpenNetSettings(false); });        Load(NetSnap().wifiOn);
        {   // the page keeps itself current while it is open: a network joined or dropped shows at once, signal strengths and new networks every 10 s
            liveSig = LiveSig(); GUARD auto id = std::make_shared<UINT_PTR>(0); auto n = std::make_shared<int>(0);
            *id = UiTimer(2000, [this, w_, id, n] { if (w_.expired()) { UiKillTimer(*id); return; } Live(++*n); });
        }
        if (!g_wifiPreview.empty()) {   // developer check: --wifipreview connecting|done|failed shows that card without joining anything
            GUARD ws mode = g_wifiPreview; connecting = L"Ucywifi_6GHz"; connStart = Now(); phase = 0; BuildConnecting(connecting);
            auto id = std::make_shared<UINT_PTR>(0); *id = UiTimer(33, [this, w_, id] { if (w_.expired() || phase != 0) { UiKillTimer(*id); return; } ConnTick(); });
            if (mode != L"connecting") UiOnce(400, [this, w_, mode] { IFALIVE ConnectDone(mode == L"done" ? ws() : ws(L"Windows couldn't reach the network (preview)."), connecting, false, false); });
        }
    }
    ws liveSig;
    static ws LiveSig() { NetState ns = NetSnap(); return ns.name + L"|" + ns.status + Fmt(L"|%d%d%d%d", ns.bars, (int)ns.needsSignIn, (int)ns.wifiOn, (int)ns.kind); }
    static bool SameList(const std::vector<WifiNet>& a, const std::vector<WifiNet>& b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); i++) if (a[i].ssid != b[i].ssid || a[i].bars != b[i].bars || a[i].connected != b[i].connected || a[i].saved != b[i].saved) return false;
        return true;
    }
    void Live(int tick) {
        if (!connecting.empty() || !expanded.empty() || !NetSnap().wifiOn) return;   // never under a connect or an open form (it would throw away what is being typed)
        ws sig = LiveSig(); bool changed = sig != liveSig; liveSig = sig;
        if (!changed && tick % 5) return;
        GUARD WifiScan(false, [this, w_, changed](bool access, std::vector<WifiNet> v) {
            IFALIVE if (!access || !connecting.empty() || !expanded.empty()) return;
            if (changed || (!v.empty() && !SameList(v, nets))) { if (!v.empty()) nets = v; Render(); }
        });
    }
    void Load(bool on, bool forceFresh = false, bool scan = true) {
        if (!connecting.empty()) return;   // rebuilding now would throw away the password box mid-connect
        connLabel = nullptr; netsHead->visible = true; NetState ns = NetSnap();
        if (!on) { formUp = false; expanded.clear(); list->Clear(); hero->Clear(); Empty(list, 0xEB5E, L"Wi-Fi is off", L"Turn it on with the switch above."); q->Relayout(); return; }
        if (nets.empty()) nets = WifiLast();
        GUARD
        if (!formUp) {   // "Scan again" with a password half typed only scans
            list->Clear(); hero->Clear();
            if (ns.kind == NetState::WiFi && !ns.name.empty()) BuildHero(ns.name, ns.bars, true, nullptr);
            if (nets.empty()) {
                WifiScan(false, [this, w_](bool, std::vector<WifiNet> v) { IFALIVE if (nets.empty() && !v.empty()) { nets = v; Render(); } });
                Skeleton(list, 4);
            } else Render();
        }
        if (!scan) { q->Relayout(); return; }   // right after joining: a scan now takes the radio off the new network for a moment, just as it is getting its address
        if (forceFresh && netsLabel) netsLabel->Set(L"Searching…");   // the press shows at once: the list often comes back the same, which looked like nothing happened
        WifiScan(true, [this, w_](bool access, std::vector<WifiNet> v) {
            IFALIVE if (netsLabel) netsLabel->Set(L"Available networks");
            if (!access) {
                formUp = false; list->Clear(); Empty(list, 0xE707, L"Windows blocked the network list", L"Allow desktop apps to use location, then try again.");
                Pill(list, L"Open location settings", 0xE707, true, [] { CloseAnd(L"ms-settings:privacy-location"); }); q->Relayout(); return;
            }
            nets = v; if (!formUp) Render();   // the new list shows when the form closes
        });
        q->Relayout(); (void)forceFresh;
    }
    void Render() {
        if (!connecting.empty()) return;
        formUp = false; connLabel = nullptr; netsHead->visible = true; list->Clear(); hero->Clear(); NetState ns = NetSnap();
        const WifiNet* conn = nullptr; for (auto& n : nets) if (n.connected) conn = &n;
        if (conn) BuildHero(conn->ssid, conn->bars, conn->secured, conn); else if (ns.kind == NetState::WiFi) BuildHero(ns.name, ns.bars, true, nullptr);
        int others = 0;
        for (auto& n : nets) if (!n.connected) { BuildRow(n); others++; }
        if (!others) { auto* l = MkLabel(list, conn ? L"No other networks nearby" : L"No networks found", FText(12), Col(K::White, K::Dim)); l->margin = Thick(4, 0, 0, 8); }
        q->Relayout();
    }
    void BuildHero(const ws& ssid, int bars, bool secured, const WifiNet* d) {
        NetState ns = NetSnap();
        if (justConnected == ssid) {   // a few seconds of confirmation after "Connect" succeeded
            auto* ok = MkBox(hero, Lay::H); ok->gap = 8; ok->margin = Thick(4, 0, 0, 8); auto* g = MkGlyph(ok, 0xE73E, 13, Col(K::Green)); g->va = Al::Center;
            auto* t = MkLabel(ok, L"Connected to " + ssid, FText(13, 600), Col(K::Green)); t->va = Al::Center;
        }
        auto* h = MkBox(hero, Lay::V); h->radius = 14; h->pad = Thick(16, 14); h->margin = Thick(0, 0, 0, 16); h->bg = LinearB(0, 0, 1, 1, {{0, Col(0x3AA6F5)}, {1, Col(0x1B58C6)}});
        auto* top = MkBox(h, Lay::H); top->gap = 14;
        Bubble(top, 0xE701, SolidB(K::White, 0x40), Col(K::White), 46);
        auto* nm = MkBox(top, Lay::V); nm->star = 1; nm->va = Al::Center;
        auto* l = MkLabel(nm, ssid, FText(16, 600)); (void)l;
        auto* st = MkBox(nm, Lay::H); st->gap = 6;
        auto* dot = MkBox(st); dot->fw = dot->fh = 7; dot->radius = 3.5f; dot->va = Al::Center; dot->bg = SolidB(ns.internet ? K::Green : ns.needsSignIn ? 0xFFD700 : 0xFFA500);
        MkLabel(st, ns.status + (secured ? L" · Secured" : L" · Open"), FText(12), Col(K::White, 0xDD));
        top->Add(new Bars(bars, Col(K::White), Col(K::White, 0x50), 1.3f));
        if (ns.needsSignIn) {   // a network with a sign-in page (hotel, campus guest, café): the link to it, right where you look after joining
            auto* s = MkBox(h, Lay::V); s->radius = 10; s->pad = Thick(12, 10); s->margin = Thick(0, 12, 0, 0); s->bg = SolidB(0x000000, 0x38);
            auto* t = MkLabel(s, L"One more step: this network wants you to sign in before the internet works.", FText(12)); t->wrap = true;
            auto* b = MiniPill(s, L"Open sign-in page", 0xE774, true, [] { CloseAnd(L"http://www.msftconnecttest.com/redirect"); }); b->margin = Thick(0, 8, 0, 0); b->ha = Al::Start;
        }
        auto* chips = MkBox(h, Lay::Wrap); chips->margin = Thick(60, 10, 0, 0); chips->gap = 6;
        auto chip = [&](wchar_t g, const ws& t) {
            if (t.empty()) return; auto* c = MkBox(chips, Lay::H); c->radius = 9; c->pad = Thick(8, 2, 9, 3); c->bg = SolidB(K::White, 0x30); c->gap = 5;
            auto* gg = MkGlyph(c, g, 10); gg->va = Al::Center; auto* tt = MkLabel(c, t, FText(11)); tt->va = Al::Center;
        };
        if (d) { chip(0xE701, d->band); chip(0xE72E, d->security); chip(0xE9D9, Fmt(L"%d%%", d->pct)); }
        chip(0xE968, ns.ip);
        auto* act = Footer(h); act->margin = Thick(0, 14, 0, 0);
        GUARD
        MiniPill(act, L"Disconnect", 0xE711, false, [this, w_] { formUp = false; WifiDisconnect(); UiOnce(900, [this, w_] { IFALIVE Load(true); }); });
        MiniPill(act, L"Forget", 0xE74D, false, [this, w_, ssid] { formUp = false; WifiForget(ssid, [this, w_] { IFALIVE nets = WifiLast(); Load(true, false, false); }); });
        MiniPill(act, L"Properties", 0xE946, false, [] { OpenNetSettings(false); });
    }
    void BuildRow(const WifiNet& n) {
        bool open = expanded == n.ssid; ws ssid = n.ssid; bool needPass = n.secured && !n.saved, ent = n.enterprise, known = n.saved; GUARD
        // opens the row's form; a network that will want a password shows the box at once, ready to type (it used to try without one first, fail, and only then ask)
        auto toggle = [this, w_, ssid, needPass, ent] {
            if (!connecting.empty()) return; expanded = expanded == ssid ? ws() : ssid; askPass = needPass; askUser = needPass && ent; formErr.clear(); savedPass.clear(); savedUser.clear(); Render();
            if (!expanded.empty() && needPass) UiOnce(80, [this, w_] { IFALIVE if (askUser && user) q->SetFocus(user); else if (pwd) q->SetFocus(pwd); });
        };
        // a network this PC already knows joins on the first tap; its "more" button opens the row (Forget)
        auto* c = ClickCard(list, [this, w_, ssid, known, ent, toggle] {
            if (!connecting.empty()) return;
            if (known && expanded != ssid) { connecting = ssid; UiOnce(0, [this, w_, ssid, ent] { IFALIVE StartConnect(ssid, L"", L"", false, ent); }); return; }
            toggle();
        }, open);
        auto* top = MkBox(c, Lay::H); top->gap = 0;
        auto* b = top->Add(new Bars(n.bars, Col(K::Accent), Col(K::White, K::CardHover), 1)); b->margin = Thick(0, 0, 17, 0);
        auto* nm = MkBox(top, Lay::V); nm->star = 1; nm->va = Al::Center;
        MkLabel(nm, n.ssid, FText(13));
        MkLabel(nm, n.band + (n.band.empty() ? L"" : L" · ") + n.security + Fmt(L" · %d%%", n.pct), FText(11), Col(K::White, K::Dim));
        auto* r = MkBox(top, Lay::H); r->gap = 8; r->va = Al::Center;
        auto* badge = MkBox(r, Lay::H); badge->radius = 8; badge->pad = Thick(7, 1, 7, 2); badge->gap = 4; badge->va = Al::Center; badge->bg = known ? SolidB(K::Accent, 0x40) : n.secured ? SolidB(K::White, K::CardHover) : SolidB(0xF2C64B, 0x40);
        auto* bg = MkGlyph(badge, known ? 0xE73E : n.secured ? 0xE72E : 0xE785, 9); bg->va = Al::Center; auto* bt = MkLabel(badge, known ? L"Saved" : n.secured ? L"Secured" : L"Open", FText(10.5f)); bt->va = Al::Center;
        if (known) { auto* more = IconBtn(r, open ? 0xE70E : 0xE712, 30, 12, toggle); more->bg = Brush{}; more->tip = L"More"; }
        else MkGlyph(r, open ? 0xE70E : 0xE70D, 10, Col(K::White, K::Dim));   // down = opens, up = closes
        if (open) BuildConnect(c, n);
    }
    void BuildConnect(View* card, const WifiNet& n) {
        auto* p = MkBox(card, Lay::V); p->margin = Thick(34, 12, 0, 2); p->hit = true;   // swallow clicks so the form doesn't collapse the row
        auto field = [&](const ws& hint, bool secret, View** boxOut, TextBox** tbOut, View** hintOut) {
            auto* h = MkLabel(p, hint, FText(11), Col(K::White, K::Dim)); h->margin = Thick(2, 0, 0, 4); h->visible = false; *hintOut = h;
            auto* box = MkBox(p); box->fh = 34; box->radius = 6; box->bg = SolidB(K::White, 0x18); box->borderW = 1; box->border = Col(K::White, 0x30); box->pad = Thick(10, 0); box->margin = Thick(0, 0, 0, 8); box->visible = false; box->hit = true;
            auto* tb = box->Add(new TextBox()); tb->font = FText(13); tb->password = secret; tb->va = Al::Center; *boxOut = box; *tbOut = tb;
            if (secret) {   // eye button: show what you typed (hard to get a long password right blind)
                tb->margin = Thick(0, 0, 30, 0); auto* eye = IconBtn(box, 0xE7B3, 26, 12); eye->ha = Al::End; eye->va = Al::Center; eye->bg = Brush{}; eye->tip = L"Show password";
                eye->onClick = [tb, eye] { tb->password = !tb->password; static_cast<Glyph*>(eye->kids[0])->Set(tb->password ? 0xE7B3 : 0xED1A); eye->tip = tb->password ? L"Show password" : L"Hide password"; tb->Invalidate(); };
            }
        };
        field(L"User name (e.g. your university email)", false, &userBox, &user, &userHint);
        field(L"Network password", true, &pwdBox, &pwd, &pwdHint);
        err = MkLabel(p, L"", FText(12), Col(0xFFA3A3)); err->wrap = true; err->visible = false; err->margin = Thick(2, 0, 0, 8);
        formUp = askPass;
        if (askPass) { pwdBox->visible = pwdHint->visible = true; pwd->SetText(savedPass, false); }   // coming back after "that password didn't work": what was typed is still there
        if (askUser) { userBox->visible = userHint->visible = true; user->SetText(savedUser, false); }
        if (!formErr.empty()) { err->Set(formErr); err->visible = true; }
        bool ent = n.enterprise; ws ssid = n.ssid; GUARD
        auto connect = [this, w_, ent, ssid] {
            if (!connecting.empty() || !pwdBox) return;
            bool usePass = pwdBox->visible; ws pass = usePass ? pwd->text : ws(), who = userBox->visible ? Trim(user->text) : ws();
            connecting = ssid;   // shuts the door at once; the card is built a moment later, outside this click (it replaces the form that was clicked)
            UiOnce(0, [this, w_, ssid, pass, who, usePass, ent] { IFALIVE StartConnect(ssid, pass, who, usePass, ent); });
        };
        auto* acts = MkBox(p, Lay::H); acts->gap = 8; acts->ha = Al::End;
        if (n.saved) { auto* fg = Pill(acts, L"Forget", 0xE74D, false, [this, w_, ssid] { expanded.clear(); WifiForget(ssid, [this, w_] { IFALIVE nets = WifiLast(); Render(); }); }); fg->pad = Thick(14, 8); }
        btn = Pill(acts, L"Connect", 0xE71B, true, connect); btn->pad = Thick(18, 8);
        pwd->onEnter = connect;
    }

    // ---- connecting: the page becomes one card that shows what is going on, then what happened ----
    int phase = 0;   // 0 connecting, 1 connected, 2 failed
    void StartConnect(const ws& ssid, const ws& pass, const ws& who, bool usePass, bool ent) {
        savedPass = pass; savedUser = who; formErr.clear(); connecting = ssid; connStart = Now(); phase = 0;
        BuildConnecting(ssid); GUARD auto id = std::make_shared<UINT_PTR>(0);
        *id = UiTimer(33, [this, w_, id] { if (w_.expired() || phase != 0 || connecting.empty()) { UiKillTimer(*id); return; } ConnTick(); });
        WifiConnect(ssid, pass, who, usePass, [this, w_, ssid, usePass, ent](ws res) { IFALIVE ConnectDone(res, ssid, usePass, ent); });
    }
    void BuildConnecting(const ws& ssid) {
        connLabel = nullptr; btn = nullptr; pwd = nullptr; user = nullptr; pwdBox = userBox = pwdHint = userHint = nullptr; err = nullptr;   // the form is going away
        formUp = false; netsHead->visible = false; list->Clear(); hero->Clear();   // just the card: the list of networks comes back when it is over
        auto* h = MkBox(hero, Lay::V); h->radius = 14; h->pad = Thick(16, 20, 16, 18); h->margin = Thick(0, 4, 0, 16); h->bg = CardBlue(); connCard = h;
        art = new ConnectArt(); h->Add(art);
        connTop = MkLabel(h, L"Connecting to", FText(11.5f), Col(K::White, 0xCC)); connTop->ha = Al::Center; connTop->margin = Thick(0, 10, 0, 2);
        auto* nm = MkLabel(h, ssid, FText(18, 600)); nm->ha = Al::Center; nm->wrap = true; nm->ta = TA::Center;
        connSub = MkLabel(h, L"Joining the network…", FText(12.5f), Col(K::White, 0xDD)); connSub->ha = Al::Center; connSub->wrap = true; connSub->ta = TA::Center; connSub->margin = Thick(0, 6, 0, 14);
        sweep = new Sweep(); h->Add(sweep); sweep->margin = Thick(24, 0);
        connActs = MkBox(h, Lay::H); connActs->gap = 8; connActs->ha = Al::Center; connActs->margin = Thick(0, 16, 0, 0); connActs->visible = false;
        q->Relayout();
    }
    void ConnTick() {   // every frame while waiting: the rings and the running light move; the words change as the wait gets longer (they only say what we know: it is still going)
        double s = (double)(Now() - connStart) / 1000.0;
        connSub->Set(s < 2 ? L"Joining the network…" : s < 6 ? L"Almost there…" : s < 10 ? L"Taking a little longer than usual…" : L"Still trying. A weak signal or a busy router can do this.");
        art->Invalidate();
    }
    void ConnectDone(const ws& res, const ws& ssid, bool usePass, bool ent) {
        GUARD
        if (res.empty()) {   // joined: the card turns green with a check and a ring, holds for a moment, then the page shows the network as connected
            phase = 1; art->Finish(1); sweep->visible = false; connCard->bg = CardGreen(); connTop->Set(L"Connected to"); connSub->Set(L"You're on the network."); q->Relayout();
            justConnected = ssid; for (auto& n : nets) n.connected = n.ssid == ssid;   // the list on this page is from before the connect: the new network is the connected one now
            nets = WifiLast(); liveSig = LiveSig();
            UiOnce(1300, [this, w_] { IFALIVE connecting.clear(); expanded.clear(); Load(true, false, false); UiOnce(4000, [this, w_] { IFALIVE justConnected.clear(); if (connecting.empty() && expanded.empty()) Load(true, false, false); }); });
            return;
        }
        if (res == L"password") {   // it wants a password (or a different one): straight back to the form, with the field open and focused
            askPass = true; askUser = ent; formErr = usePass ? ws(L"That password didn't work. Try again.") : ws(L"Windows couldn't sign in with what it has saved for this network. Type the password again."); connecting.clear(); expanded = ssid; Render();
            UiOnce(80, [this, w_] { IFALIVE if (askUser && user) q->SetFocus(user); else if (pwd) q->SetFocus(pwd); });
            return;
        }
        phase = 2; art->Finish(2); sweep->visible = false; connCard->bg = CardRed(); connTop->Set(L"Couldn't connect to"); connSub->Set(res); connActs->visible = true;
        MiniPill(connActs, L"Try again", 0xE72C, false, [this, w_, ssid, usePass, ent] { UiOnce(0, [this, w_, ssid, usePass, ent] { IFALIVE connecting.clear(); StartConnect(ssid, savedPass, savedUser, usePass, ent); }); });
        if (ent) MiniPill(connActs, L"Use Windows' list", 0xE701, false, [] { CloseAnd(L"ms-availablenetworks:"); });   // work and campus networks can need a certificate prompt only Windows can show
        MiniPill(connActs, L"Back", 0xE72B, false, [this, w_] { UiOnce(0, [this, w_] { IFALIVE connecting.clear(); expanded.clear(); Load(true); }); });
        q->Relayout();
    }
};

// ======================================================= Bluetooth
wchar_t BtGlyph(const ws& name) {
    ws n = Lower(name); auto has = [&](const wchar_t* s) { return n.find(s) != ws::npos; };
    auto word = [&](const wchar_t* w) { size_t L = wcslen(w); for (size_t i = n.find(w); i != ws::npos; i = n.find(w, i + 1)) if ((i == 0 || !iswalpha(n[i - 1])) && (i + L >= n.size() || !iswalpha(n[i + L]))) return true; return false; };   // "pen" the pen, not the middle of "Spencer's iPhone"
    if (word(L"pen")) return 0xEDC6; if (has(L"mouse")) return 0xE962; if (has(L"keyboard")) return 0xE765;
    if (has(L"speaker") || has(L"flip") || has(L"charge") || has(L"boom") || has(L"soundlink") || (n.size() > 3 && n.substr(n.size() - 3) == L" go")) return 0xE7F5;
    if (has(L"bud") || has(L"pod") || has(L"head") || has(L"jbl") || has(L"ear") || has(L"sony")) return 0xE7F6;
    if (has(L"phone") || has(L"galaxy") || has(L"pixel") || has(L"ultra")) return 0xE8EA;
    if (has(L"controller") || has(L"xbox") || has(L"pad")) return 0xE7FC;
    return 0xE702;
}
struct BtPage : PageBase {
    View* content; std::vector<BtDev> devs, found; bool searching = false, searched = false; ws selected; std::map<ws, ws> status; Toggle* tg = nullptr; int step = 0; bool dots = false; View* scan = nullptr;
    ws Show(const ws& s) { return !s.empty() && s.back() == L'…' ? Dots(s.substr(0, s.size() - 1).c_str(), step) : s; }   // "Connecting…" animates its dots
    void EnsureDots() {   // while anything is connecting, redraw the status text every 400 ms
        if (dots) return; dots = true; GUARD auto id = std::make_shared<UINT_PTR>(0);
        *id = UiTimer(400, [this, w_, id] { if (w_.expired()) { UiKillTimer(*id); return; } if (status.empty()) { UiKillTimer(*id); dots = false; return; } step++; Render(devs); });
    }
    BtPage(QuickPanel* p) : PageBase(p) {
        auto* h = PageHeader(this, L"Bluetooth", [p] { p->Back(); }); h->gap = 10;   // Scan sits up here: under the list it was a scroll away
        scan = MiniPill(h, L"Scan", 0xE721, true, [this] { Search(); }); scan->va = Al::Center; tg = h->Add(new Toggle()); tg->va = Al::Center; tg->Set(NetSnap().btOn);
        GUARD tg->onChange = [this, w_](bool on) { NetSetBt(on); UiOnce(on ? 1200 : 200, [this, w_] { IFALIVE Load(); }); };
        content = MkBox(this, Lay::V);
        auto* f = Footer(this); MiniPill(f, L"Bluetooth settings", 0xE713, false, [] { OpenNetSettings(true); });
        MiniPill(f, L"Refresh", 0xE72C, false, [this] { Load(true); });
        Load();
        {   // the page keeps itself current: DeskBar is told when a device connects or drops (netsvc.cpp), this shows it within two seconds
            auto id = std::make_shared<UINT_PTR>(0); auto on = std::make_shared<bool>(NetSnap().btOn);
            *id = UiTimer(2000, [this, w_, id, on] {
                if (w_.expired()) { UiKillTimer(*id); return; }
                bool now = NetSnap().btOn; if (now != *on) { *on = now; tg->Set(now); Load(); return; }   // switched from the tile, a key or Windows
                if (!now || !status.empty()) return;   // a connect in progress draws itself
                auto v = BtCached(); bool same = v.size() == devs.size(); for (size_t i = 0; same && i < v.size(); i++) same = v[i].id == devs[i].id && v[i].connected == devs[i].connected && v[i].battery == devs[i].battery && v[i].name == devs[i].name;
                if (!same) Render(v);
            });
        }
    }
    void Load(bool asked = false) {
        content->Clear(); scan->visible = NetSnap().btOn; if (!NetSnap().btOn) { Empty(content, 0xE702, L"Bluetooth is off", L"Turn it on to use your pen, earbuds and other devices."); q->Relayout(); return; }
        auto cached = BtCached(); GUARD
        if (!cached.empty() && !asked) Render(cached); else { SectionLabel(content, asked ? L"Searching…" : L"Connected"); Skeleton(content, 2); }   // Refresh: the placeholder rows show that the press was taken
        BtDevices([this, w_](std::vector<BtDev> v) { IFALIVE Render(v); });
        q->Relayout();
    }
    void Poll(const ws& id, bool wantConnected, int tries) {
        GUARD
        BtDevices([this, w_, id, wantConnected, tries](std::vector<BtDev> v) {
            IFALIVE
            bool ok = false; for (auto& d : v) if (d.id == id && d.connected == wantConnected) ok = true;
            if (ok) { status.erase(id); if (!wantConnected) selected.clear(); Render(v); NetRefresh(); return; }
            if (tries <= 0) { if (wantConnected) status[id] = L"Couldn't connect · is it on and nearby?"; else status.erase(id); Render(devs); UiOnce(4000, [this, w_, id] { IFALIVE status.erase(id); Render(devs); }); return; }
            UiOnce(500, [this, w_, id, wantConnected, tries] { IFALIVE Poll(id, wantConnected, tries - 1); });
        });
    }
    void Connect(const BtDev& d) {
        if (status.count(d.id)) return; ws id = d.id; status[id] = L"Connecting…"; Render(devs); EnsureDots(); GUARD
        BtConnectAudio(id, true, [this, w_, id](int r) {
            IFALIVE
            if (r == 0) { Poll(id, true, 16); return; }
            status[id] = r == 1 ? L"Nothing to do here · it connects by itself when it is switched on and nearby" : L"Couldn't connect · is it on, nearby and not connected to another device?"; Render(devs);   // 1 = no audio side: a mouse, keyboard or pen
            UiOnce(4000, [this, w_, id] { IFALIVE status.erase(id); Render(devs); });
        });
    }
    void Disconnect(const BtDev& d) {
        ws id = d.id; status[id] = L"Disconnecting…"; Render(devs); EnsureDots(); GUARD
        BtConnectAudio(id, false, [this, w_, id](int r) {
            IFALIVE
            if (r != 0) { status.erase(id); selected.clear(); OpenNetSettings(true); return; }
            Poll(id, false, 10);
        });
    }
    // Scan: the search runs right here (it used to hand off to Windows' "Add a device" window, which did not always come up)
    void Search() {
        if (searching || !NetSnap().btOn) return; searching = true; searched = true; found.clear(); Render(devs); GUARD
        BtFindNew([this, w_](std::vector<BtDev> v, bool done) { IFALIVE if (done) searching = false; found = v; if (status.empty() || done) Render(devs); });
    }
    void Forget(const BtDev& d) {
        ws id = d.id; status[id] = L"Forgetting…"; Render(devs); EnsureDots(); GUARD
        BtForget(d, [this, w_, id](bool ok) {
            IFALIVE status.erase(id); selected.clear();
            if (ok) { Load(); NetRefresh(); return; }
            status[id] = L"Windows wouldn't forget it"; Render(devs); UiOnce(4000, [this, w_, id] { IFALIVE status.erase(id); Render(devs); });
        });
    }
    void Pair(const BtDev& d) {
        if (status.count(d.id)) return; ws id = d.id; status[id] = L"Pairing…"; Render(devs); EnsureDots(); GUARD
        BtPair(id, [this, w_, id](int r) {
            IFALIVE status.erase(id);
            if (r == 0) { std::erase_if(found, [&](const BtDev& x) { return x.id == id; }); Load(); NetRefresh(); return; }
            status[id] = r == 1 ? L"Pairing was cancelled" : L"Couldn't pair · put it in pairing mode and try again"; Render(devs);
            UiOnce(4000, [this, w_, id] { IFALIVE status.erase(id); Render(devs); });
        });
    }
    void RenderFound() {
        if (!searching && !searched) return;
        SectionLabel(content, searching ? L"Searching for new devices…" : L"New devices");
        if (searching && found.empty()) { Skeleton(content, 2); return; }
        if (searching) { auto* sw = new Sweep(); content->Add(sw); sw->margin = Thick(4, 0, 4, 10); }   // still looking: more can turn up
        if (found.empty()) { auto* l = MkLabel(content, L"Nothing found. Put the device in pairing mode and press Scan again.", FText(12), Col(K::White, K::Dim)); l->wrap = true; l->margin = Thick(4, 0, 0, 12); return; }
        for (auto& d : found) {
            BtDev dev = d; auto it = status.find(d.id); bool busy = it != status.end();
            auto* c = ClickCard(content, [this, dev] { Pair(dev); }); auto* row = MkBox(c, Lay::H); row->gap = 12;
            Bubble(row, BtGlyph(d.name), SolidB(K::White, K::CardHover), Col(K::White), 32);
            auto* nm = MkBox(row, Lay::V); nm->star = 1; nm->va = Al::Center; MkLabel(nm, d.name, FText(13)); MkLabel(nm, busy ? Show(it->second) : ws(L"Not paired"), FText(11.5f), Col(busy ? K::Accent : K::White, busy ? 255 : K::Dim));
            if (!busy) { auto* b = MiniPill(row, L"Pair", 0xE710, true, [this, dev] { Pair(dev); }); b->va = Al::Center; b->ha = Al::End; }
        }
    }
    void Render(const std::vector<BtDev>& v) {
        devs = v; content->Clear();
        SectionLabel(content, L"Connected");
        std::vector<BtDev> conn, paired; for (auto& d : v) (d.connected ? conn : paired).push_back(d);
        if (conn.empty()) { auto* l = MkLabel(content, L"Nothing connected right now", FText(12), Col(K::White, K::Dim)); l->margin = Thick(4, 0, 0, 12); }
        else {
            auto* grid = MkBox(content, Lay::Uniform); grid->cols = 2; grid->gap = 6; grid->margin = Thick(0, 0, 0, 10);
            for (auto& d : conn) {
                BtDev dev = d; auto* t = ClickCard(grid, [this, dev] { selected = selected == dev.id ? ws() : dev.id; Render(devs); });
                t->pad = Thick(12); t->margin = Thick(0); t->bg = LinearB(0.5f, 0, 0.5f, 1, {{0, Col(K::Accent, 0x30)}, {1, Col(K::White, 0x10)}});
                Bubble(t, BtGlyph(d.name), SolidB(K::Accent), Col(K::Black), 40)->ha = Al::Start;
                auto* nm = MkLabel(t, d.name, FText(13, 600)); nm->margin = Thick(0, 10, 0, 2);
                auto* st = MkBox(t, Lay::H); st->gap = 6; auto* dot = MkBox(st); dot->fw = dot->fh = 7; dot->radius = 3.5f; dot->bg = SolidB(K::Green); dot->va = Al::Center;
                auto it = status.find(d.id); MkLabel(st, it != status.end() ? Show(it->second) : d.battery >= 0 ? Fmt(L"Connected · %d%%", d.battery) : ws(L"Connected"), FText(11.5f), Col(d.battery >= 0 && d.battery <= 20 && it == status.end() ? 0xFFB347 : K::White, d.battery >= 0 && d.battery <= 20 ? 255 : K::Dim));   // charge, amber when low
                if (selected == d.id && it == status.end()) {
                    auto* row = MkBox(t, Lay::H); row->gap = 6; row->margin = Thick(0, 10, 0, 0);
                    MiniPill(row, L"Disconnect", 0, false, [this, dev] { Disconnect(dev); }); MiniPill(row, L"Forget", 0, false, [this, dev] { Forget(dev); });
                }
            }
        }
        RenderFound();   // nearby devices: between what is connected and what is paired
        if (!paired.empty()) {
            SectionLabel(content, L"Paired");
            for (auto& d : paired) {
                BtDev dev = d; auto it = status.find(d.id); bool busy = it != status.end();
                auto* c = ClickCard(content, [this, dev] { if (!status.count(dev.id)) { selected = selected == dev.id ? ws() : dev.id; Render(devs); } }); auto* row = MkBox(c, Lay::H); row->gap = 12;   // only the Connect button connects: a stray tap or sideways swipe on the row used to
                Bubble(row, BtGlyph(d.name), SolidB(K::White, K::CardHover), Col(K::White), 32);
                auto* nm = MkBox(row, Lay::V); nm->star = 1; nm->va = Al::Center; MkLabel(nm, d.name, FText(13)); MkLabel(nm, busy ? Show(it->second) : ws(L"Not connected"), FText(11.5f), Col(busy ? K::Accent : K::White, busy ? 255 : K::Dim));
                if (!busy) { auto* b = MiniPill(row, L"Connect", 0xE702, true, [this, dev] { Connect(dev); }); b->va = Al::Center; b->ha = Al::End; }
                if (!busy) { auto* more = IconBtn(row, 0xE712, 30, 12, [this, dev] { selected = selected == dev.id ? ws() : dev.id; Render(devs); }); more->bg = Brush{}; more->va = Al::Center; more->tip = L"More"; }
                if (!busy && selected == d.id) { auto* r2 = MkBox(c, Lay::H); r2->gap = 6; r2->margin = Thick(44, 10, 0, 0); MiniPill(r2, L"Forget", 0xE74D, false, [this, dev] { Forget(dev); }); MiniPill(r2, L"Settings", 0xE713, false, [] { OpenNetSettings(true); }); }
            }
        }
        q->Relayout();
    }
};

static bool WinAccentAvailable() { DWORD v = 0, n = sizeof v; return RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\DWM", L"AccentColor", RRF_RT_REG_DWORD, nullptr, &v, &n) == 0; }
// Paints the bars and the panel's background in a theme without rebuilding anything (a rebuild mid-drag would end the drag). Text and cards follow on release.
void ThemeRepaintLive(QuickPanel* qp, const ws& id) {
    SetTheme(id); if (qp) qp->root->bg = PanelBrush();
    for (auto* b : AllBars()) b->root->bg = FadeB(K::Bar);
    InvalidateAllWnds();
}
// The panel closed without Use: everything goes back to the colour that is saved.
} void ThemePreviewEnd(QuickPanel* qp) { ws cur = ThemeIdNow(); SetTheme(S.theme); if (ThemeIdNow() != cur) ThemeRepaintLive(qp, S.theme); SetDeskModeTheme(ThemeOf(L"deskmode")); } namespace {   // DeskMode's colour tried on and not used goes back too
// a bar of every colour a custom theme can take (each spot drawn in the accent that hue gives), with a thumb wearing the picked one
// the three dots, drawn as circles so they sit exactly in the middle
struct DotsBtn : View {
    DotsBtn() { hit = true; fw = fh = 34; radius = 10; bgHover = SolidB(K::White, 0x22); }
    void PaintContent(Gfx& g) override { for (int i = -1; i <= 1; i++) g.Circle(rc.cx() + i * 8, rc.cy(), 2.2f, Col(K::White)); }
};
struct HueBar : View {
    float value = 300; int special = 0; bool drag = false, strength = false, plain = false;   // plain: the rainbow only, no black/white ends (the fade colour)
    std::function<void(float)> onChange; std::function<void()> onRelease;   // special: 1 = the black end of the bar, 2 = the white end
    static constexpr float Z = 0.07f;   // share of the track each end takes
    HueBar() { hit = true; fh = 34; }
    Sz MeasureContent(Sz) override { return {120, 34}; }
    void From(float x) { float a = rc.l + 14, b = rc.r - 14; float pos = b > a ? std::clamp((x - a) / (b - a), 0.f, 1.f) : 0;
        if (strength || plain) value = pos * 359.f; else if (pos < Z) special = 1; else if (pos > 1 - Z) special = 2; else { special = 0; value = (pos - Z) / (1 - 2 * Z) * 359.f; }
        if (onChange) onChange(value); Invalidate(); }   // colours first, then the paint
    bool OnDown(float x, float, bool) override { drag = true; From(x); return true; }
    void OnDrag(float x, float) override { if (drag) From(x); }
    void OnUp(float x, float) override { if (drag) { drag = false; From(x); if (onRelease) UiOnce(1, onRelease); } }   // after the press: the page, this bar included, is rebuilt in the new colour
    void PaintContent(Gfx& g) override {
        float a = rc.l + 14, b = rc.r - 14, cy = rc.cy();
        auto acc = [this](float h) { if (strength) { auto c = ColFor(CurrentTheme(), K::Accent); return h <= 0 ? c : FadeEnd(CurrentTheme(), c, h * 100.f / 359.f, 0.002f); }   /* toward the fade colour when one is picked, as the bar fades */ ThemeDef t{L"custom", L"Custom", fmodf(h, 360), false, 0}; return ColFor(t, K::Accent); };
        Rf track{rc.l, cy - 9, rc.r, cy + 9}; g.PushClip(track, 9); const int n = 36;   // brushes take 3 stops: the rainbow is drawn in slices
        float z = strength || plain ? 0.f : Z, w = track.w();
        if (!strength && !plain) { g.Fill({track.l, track.t, track.l + w * z + 0.5f, track.b}, SolidC(D2D1::ColorF(0.04f, 0.04f, 0.04f))); g.Fill({track.r - w * z, track.t, track.r, track.b}, SolidC(D2D1::ColorF(1, 1, 1))); }   // black and white at the ends
        for (int i = 0; i < n; i++) { float x0 = track.l + w * (z + (1 - 2 * z) * i / n), x1 = track.l + w * (z + (1 - 2 * z) * (i + 1) / n) + 0.5f; g.Fill({x0, track.t, x1, track.b}, LinearB(0, 0.5f, 1, 0.5f, {{0, acc(359.f * i / n)}, {1, acc(359.f * (i + 1) / n)}})); }
        g.PopClip();
        float pos = strength || plain ? value / 359.f : special == 1 ? Z / 2 : special == 2 ? 1 - Z / 2 : Z + (1 - 2 * Z) * value / 359.f, x = a + (b - a) * pos; ThemeDef t{L"custom", L"Custom", value, false, 0};
        g.Circle(x, cy, 14, D2D1::ColorF(1, 1, 1, 1)); g.Circle(x, cy, 11, strength ? acc(value) : plain ? ColFor(t, K::Accent) : special == 1 ? D2D1::ColorF(0.04f, 0.04f, 0.04f) : special == 2 ? D2D1::ColorF(0.85f, 0.85f, 0.85f) : ColFor(t, K::Accent));
    }
};

// The colour pad: every colour across (the hue), how vivid it is down (grey at the bottom); the light bar beside it runs white, the colour, black.
// Light bar position t (0 top .. 1 bottom): under 0.10 = the White theme, over 0.92 = Black, between 0.20 and 0.30 the colour as it is, darker below.
struct PadState { float hue = 300, sat = 100, t = 0.25f; };
static int LightZone(float t) { return t < 0.10f ? 2 : t > 0.92f ? 1 : 0; }   // the theme kind it lands on: 2 = white, 1 = black, 0 = a colour
static float LightVal(float t) { return t <= 0.30f ? 1.f : std::clamp((0.92f - t) / 0.62f, 0.f, 1.f); }
float LightStartOf(const ThemeDef& cur) { return cur.kind == 1 ? 0.96f : cur.kind == 2 ? 0.04f : cur.val >= 1 ? 0.25f : 0.92f - cur.val * 0.62f; }   // where the light bar's handle starts for the colour in use
// The theme id the colour picker gives (the same ids DeskDrawer and DeskTune's pickers make): black and white at the light bar's ends; a ready-made colour not moved
// keeps its name with the fade ("blue:40"); anything else is "custom:<hue>:<fade>", with ":<vividness>:<light>" when either is below 100.
ws ColourIdFrom(float t, const ws& base, bool moved, float hue, float fade, float sat, float soft, float fadeHue) {   // soft/fadeHue: the PC's softness + fade colour (":sat:val:soft:fadeHue")
    if (int z = LightZone(t)) return z == 1 ? L"black" : !moved && EqI(base, L"light") ? L"light" : L"white";   // black and white: no fade
    ws f = Fmt(L":%d", (int)lroundf(fade)); int sv = (int)lroundf(sat), val = (int)lroundf(LightVal(t) * 100);
    if (!base.empty() && !moved) return base + f;
    ws extra = soft >= 0.5f || fadeHue >= 0 ? Fmt(L":%d:%d:%d:%d", sv, val, (int)lroundf(soft), fadeHue >= 0 ? (int)lroundf(fadeHue) : -1) : sv < 100 || val < 100 ? Fmt(L":%d:%d", sv, val) : ws();
    return Fmt(L"custom:%d", (int)lroundf(hue)) + f + extra;
}
static D2D1_COLOR_F PadColor(const PadState& s, bool accent, bool bright) {   // the colour a custom theme gives at this spot (accent = the bright one, else a surface)
    ThemeDef d{L"custom", L"Custom", s.hue, false, 0, s.sat / 100, bright ? 1.f : LightVal(s.t)}; return ColFor(d, accent ? K::Accent : 0x1257B8);
}
struct ColorPad : View {
    PadState* s; bool drag = false; std::function<void()> onChange;
    ColorPad(PadState* st) : s(st) { hit = true; fh = 150; }
    Sz MeasureContent(Sz) override { return {120, 150}; }
    Rf Pad() const { return {rc.l + 11, rc.t + 11, rc.r - 11, rc.b - 11}; }
    void From(float x, float y) { Rf p = Pad(); s->hue = std::clamp((x - p.l) / p.w(), 0.f, 1.f) * 359.f; s->sat = (1 - std::clamp((y - p.t) / (p.b - p.t), 0.f, 1.f)) * 100.f; if (onChange) onChange(); Invalidate(); }
    bool OnDown(float x, float y, bool) override { drag = true; From(x, y); return true; }
    void OnDrag(float x, float y) override { if (drag) From(x, y); }
    void OnUp(float x, float y) override { if (drag) { drag = false; From(x, y); } }
    void PaintContent(Gfx& g) override {
        Rf p = Pad(); g.PushClip(p, 12); const int n = 36;   // brushes take 3 stops: the spectrum is drawn in slices
        for (int i = 0; i < n; i++) { PadState a{359.f * i / n, 100, 0}, b{359.f * (i + 1) / n, 100, 0}; g.Fill({p.l + p.w() * i / n, p.t, p.l + p.w() * (i + 1) / n + 0.5f, p.b}, LinearB(0, 0.5f, 1, 0.5f, {{0, PadColor(a, true, true)}, {1, PadColor(b, true, true)}})); }
        PadState grey{0, 0, 0}; auto gc = PadColor(grey, true, true); g.Fill(p, LinearB(0, 0, 0, 1, {{0, D2D1::ColorF(gc.r, gc.g, gc.b, 0)}, {1, gc}}));   // vivid at the top, grey at the bottom
        g.PopClip();
        float x = p.l + p.w() * s->hue / 359.f, y = p.t + (p.b - p.t) * (1 - s->sat / 100.f);
        g.Circle(x, y, 11, D2D1::ColorF(1, 1, 1, 1)); g.Circle(x, y, 8, PadColor(*s, false, true));
    }
};
struct LightBar : View {
    PadState* s; bool drag = false; std::function<void()> onChange;
    LightBar(PadState* st) : s(st) { hit = true; fw = 34; fh = 150; }
    Sz MeasureContent(Sz) override { return {34, 150}; }
    Rf Track() const { return {rc.cx() - 11, rc.t + 14, rc.cx() + 11, rc.b - 14}; }
    void From(float y) { Rf t = Track(); s->t = std::clamp((y - t.t) / (t.b - t.t), 0.f, 1.f); if (onChange) onChange(); Invalidate(); }
    bool OnDown(float, float y, bool) override { drag = true; From(y); return true; }
    void OnDrag(float, float y) override { if (drag) From(y); }
    void OnUp(float, float y) override { if (drag) { drag = false; From(y); } }
    void PaintContent(Gfx& g) override {
        Rf t = Track(); float h = t.b - t.t; auto c = PadColor(*s, true, true); auto white = D2D1::ColorF(1, 1, 1), black = D2D1::ColorF(0.04f, 0.04f, 0.04f);
        g.PushClip(t, 11);
        auto seg = [&](float a, float b, D2D1_COLOR_F ca, D2D1_COLOR_F cb) { g.Fill({t.l, t.t + h * a, t.r, t.t + h * b + 0.5f}, LinearB(0.5f, 0, 0.5f, 1, {{0, ca}, {1, cb}})); };
        seg(0, 0.2f, white, c); seg(0.2f, 0.3f, c, c); seg(0.3f, 1, c, black);
        g.PopClip();
        float y = t.t + h * s->t; int z = LightZone(s->t);
        g.Circle(rc.cx(), y, 14, D2D1::ColorF(1, 1, 1, 1)); g.Circle(rc.cx(), y, 11, z == 2 ? white : z == 1 ? black : PadColor(*s, false, false));
    }
};

// ======================================================= Color
// Top to bottom: what you get (live), the two sliders with Cancel / Use, ready-made colours, then two shortcuts. Every way of picking ends in the same restart.
struct ThemePage : PageBase {
    // dm: DeskMode's colour. With "Same colour for every app" on (Settings > Colours), a pick here is every Desk app's colour; off, only this app's.
    static void Apply(const ws& id, bool dm) {
        if (dm) { ThemeSet(L"deskmode", id); if (!ThemesSeparate()) S.theme = id; } else { S.theme = id; SharedThemeWrite(id); }
        SaveSettingsNow(); ClosePanels(); UiOnce(300, [] { AppQuit(true); });
    }
    struct St { PadState pad; float fade, soft = 0, fadeHue = -1; bool moved = false; ws base; };
    ThemePage(QuickPanel* p, bool dm) : PageBase(p) {
        PageHeader(this, dm ? L"DeskMode colour" : L"Color", [p, dm] { if (dm) p->ShowDetail(MakeDisplayPage(p), true); else p->Back(); });
        ws what = ThemesSeparate() ? ws(dm ? L"DeskMode's own colour." : L"The bar's and the panels' own colour.") : ws(L"Every Desk app's colour (one colour for all is on in Settings > Colours).");
        auto* sub = MkLabel(this, what + L" DeskBar restarts for a second to apply it.", FText(12), Col(K::White, K::Dim)); sub->wrap = true; sub->margin = Thick(4, 0, 0, 12);
        QuickPanel* qp = q; const ThemeDef cur = dm ? DeskModeTheme() : CurrentTheme(); float curGrad = dm ? DeskModeGrad() : ThemeGrad();
        auto st = std::make_shared<St>();
        st->pad.hue = cur.kind != 0 ? 300.f : cur.hue >= 0 ? cur.hue : 205.f;   // the pad sits on the colour in use (Blue is the unshifted original, about 205)
        st->pad.sat = cur.sat * 100; st->pad.t = LightStartOf(cur);
        st->fade = curGrad > 0 ? curGrad : 0.f; st->soft = cur.softness * 100; st->fadeHue = cur.fadeHue;   // the far end of the gradient: "custom:<hue>:<fade>", 0 = none
        st->base = (cur.kind == 0 && !EqI(cur.id, L"custom")) || EqI(cur.id, L"light") ? ws(cur.id) : ws();   // a ready-made colour keeps its exact look until the colour bar is moved ("blue:40")
        bool previewing = !dm && !EqI(ThemeIdNow(), S.theme);

        // 1. the preview: the colour you would get
        auto* pv = MkBox(this, Lay::H); pv->radius = 14; pv->pad = Thick(16, 0); pv->fh = 60; pv->margin = Thick(0, 0, 0, 10);
        auto* nm = MkLabel(pv, L"", FText(15, 600), Col(K::White)); nm->va = Al::Center;
        auto show = [pv, nm, st](const ThemeDef& t) {
            pv->bg = LinearB(0, 0, 1, 1, {{0, ColFor(t, K::Bar)}, {1, ColFor(t, K::Accent)}});
            nm->Set(ws(t.name) + (t.kind == 0 && st->fade >= 0.5f ? Fmt(L", %d%% fade", (int)lroundf(st->fade)) : ws())); pv->Invalidate(); };
        show(cur);

        // 2. the sliders
        auto* card = MkBox(this, Lay::V); card->bg = SolidB(K::White, 0x10); card->radius = 14; card->pad = Thick(14, 12); card->gap = 8; card->margin = Thick(0, 0, 0, 12);
        auto head = [](View* c, const wchar_t* t, ws hint) { auto* r = MkBox(c, Lay::H); MkLabel(r, t, FText(12.5f, 600)); auto* h = MkLabel(r, hint, FText(11), Col(K::White, K::Dim)); h->ha = Al::End; h->star = 1; return h; };
        head(card, L"Colour", L"colour, vividness, light");
        auto* both = MkBox(card, Lay::H); both->gap = 10;
        auto* pad = both->Add(new ColorPad(&st->pad)); pad->star = 1; auto* lite = both->Add(new LightBar(&st->pad));
        auto* fadeBox = MkBox(card, Lay::V); fadeBox->gap = 8; fadeBox->visible = !LightZone(st->pad.t);
        auto* fv = head(fadeBox, L"Fade", st->fade >= 0.5f ? Fmt(L"%d%% lighter on the right", (int)lroundf(st->fade)) : ws(L"off"));
        auto* bar2 = fadeBox->Add(new HueBar()); bar2->value = st->fade * 359.f / 100.f; bar2->strength = true;
        auto* fcv = head(fadeBox, L"Fade colour", st->fadeHue < 0 ? ws(L"a lighter shade") : ws(L"your pick"));
        auto* bar3 = fadeBox->Add(new HueBar()); bar3->plain = true; bar3->value = st->fadeHue >= 0 ? st->fadeHue : fmodf(st->pad.hue + 330, 360);
        // vividness is also the pad's up-down; softness turns the bar's colour pastel
        auto slider = [card, head](const wchar_t* t, const wchar_t* hint, float v) { head(card, t, hint); auto* s = card->Add(new Slider()); s->value = v; return s; };
        auto* vivid = slider(L"Saturation", L"grey to vivid", st->pad.sat);
        auto* soft = slider(L"Softness", L"deep to pastel", st->soft);
        auto id = [st]() -> ws { return ColourIdFrom(st->pad.t, st->base, st->moved, st->pad.hue, st->fade, st->pad.sat, st->soft, st->fadeHue); };
        auto paint = [qp, id, show, lite, pad, bar2, fadeBox, st, dm] {   // DeskMode: only the preview strip takes the colour (the bar is not DeskMode's)
            fadeBox->Show(!LightZone(st->pad.t));
            if (dm) { SetDeskModeTheme(id()); show(DeskModeTheme()); } else { ThemeRepaintLive(qp, id()); show(CurrentTheme()); }
            lite->Invalidate(); pad->Invalidate(); bar2->Invalidate(); };   // while dragging: the bars, the panel and the preview take the colour at once
        pad->onChange = [st, paint, vivid] { st->moved = true; vivid->Set(st->pad.sat); paint(); };
        lite->onChange = [st, paint] { st->moved = true; paint(); };
        vivid->onChange = [st, paint](float v, bool) { st->pad.sat = v; st->moved = true; paint(); };
        soft->onChange = [st, paint](float v, bool) { st->soft = v; st->moved = true; paint(); };
        bar3->onChange = [st, fcv, paint](float h) { st->fadeHue = h; st->moved = true; fcv->Set(L"your pick"); paint(); };
        bar2->onChange = [st, fv, paint](float h) { st->fade = h * 100.f / 359.f; fv->Set(st->fade >= 0.5f ? Fmt(L"%d%% lighter on the right", (int)lroundf(st->fade)) : ws(L"off")); paint(); };
        auto* row = MkBox(card, Lay::H); row->gap = 8; row->ha = Al::End; row->margin = Thick(0, 4, 0, 0);
        auto pill = [row](const wchar_t* t, bool primary, std::function<void()> fn) { auto* b = MkBox(row, Lay::H); b->hit = true; b->radius = 10; b->pad = Thick(16, 8); b->bg = primary ? SolidB(K::Accent) : SolidB(K::White, 0x14); b->bgHover = primary ? SolidB(K::Accent) : SolidB(K::White, 0x22); b->onClick = std::move(fn); MkLabel(b, t, FText(13, primary ? 600 : 400), primary ? Col(K::Black) : Col(K::White)); };
        if (previewing) pill(L"Cancel", false, [qp] { SetTheme(S.theme); qp->root->bg = PanelBrush(); qp->ShowDetail(MakeThemePage(qp), true); InvalidateAllWnds(); });
        pill(L"Use this colour", true, [id, dm] { Apply(id(), dm); });

        // 3. ready-made
        SectionLabel(this, L"Ready-made");
        auto* grid = MkBox(this, Lay::Uniform); grid->cols = 4; grid->gap = 6;
        for (int i = 0; i < kThemeCount; i++) {
            const ThemeDef& t = kThemes[i]; bool on = EqI(t.id, cur.id); ws tid = t.id;   // by name: the theme in use is a copy (core.cpp ParseTheme)
            auto* c = ClickCard(grid, [tid, dm] { Apply(tid, dm); }, on);
            c->pad = Thick(4, 10); c->margin = Thick(0);
            auto* sw = MkBox(c); sw->fw = sw->fh = 40; sw->radius = 20; sw->ha = Al::Center; sw->bg = LinearB(0, 0, 1, 1, {{0, ColFor(t, K::Bar)}, {1, ColFor(t, K::Accent)}});
            if (on) { auto* g = MkGlyph(sw, 0xE73E, 20, Col(K::White)); g->ha = g->va = Al::Center; }
            auto* l = MkLabel(c, t.name, FText(12.5f, on ? 600 : 400)); l->ha = Al::Center; l->margin = Thick(0, 8, 0, 0);
        }

        // 4. shortcuts
        auto* sc = MkBox(this, Lay::Uniform); sc->cols = WinAccentAvailable() ? 2 : 1; sc->gap = 6; sc->margin = Thick(0, 10, 0, 0);
        auto chip = [sc](bool on, wchar_t glyph, const wchar_t* t, std::function<void()> fn) { auto* c = ClickCard(sc, std::move(fn), on); c->lay = Lay::H; c->gap = 10; c->pad = Thick(14, 12); c->margin = Thick(0);
            auto* g = MkGlyph(c, glyph, 16); g->va = Al::Center; auto* l = MkLabel(c, t, FText(13)); l->va = Al::Center; };
        if (WinAccentAvailable()) chip(EqI(cur.id, L"accent"), 0xE771, L"Windows accent", [dm] { Apply(L"accent", dm); });
        chip(false, 0xE790, L"Match my wallpaper", [sub, dm] {   // the theme nearest to the wallpaper's strongest colour
            ws w = WallpaperThemeId();
            if (w.empty()) { sub->Set(L"Your wallpaper has no strong colour to match. Pick one above."); return; }
            if (EqI(w, (dm ? DeskModeTheme() : CurrentTheme()).id)) { sub->Set(L"This colour already matches your wallpaper."); return; }
            Apply(w, dm); });
    }
};

// ======================================================= Sound
struct SoundPage : PageBase {
    View *outputs, *mics, *mixer; std::vector<AudioDev> devs, micDevs; MicState micShown;
    SoundPage(QuickPanel* p) : PageBase(p) {
        PageHeader(this, L"Sound", [p] { p->Back(); });
        SectionLabel(this, L"Output"); outputs = MkBox(this, Lay::V);
        auto* sp0 = MkBox(this); sp0->fh = 8; SectionLabel(this, L"Microphone"); mics = MkBox(this, Lay::V);
        auto* sp = MkBox(this); sp->fh = 8; SectionLabel(this, L"Volume mixer"); mixer = MkBox(this, Lay::V);
        auto* f = Footer(this); MiniPill(f, L"Sound settings", 0xE713, false, [] { CloseAnd(L"ms-settings:sound"); }); MiniPill(f, L"App volumes", 0xE9E9, false, [] { CloseAnd(L"ms-settings:apps-volume"); });
        GUARD
        AudioDevices([this, w_](std::vector<AudioDev> d) {
            IFALIVE devs = d;
            AudioMics([this, w_, d](std::vector<AudioDev> mc) {
                IFALIVE micDevs = mc;
                AudioApps([this, w_, d](std::vector<AppAudio> a) { IFALIVE shownApps = AppKey(a); Build(d, a); });
            });
        });
        {   // the microphone muted or unmuted elsewhere (a headset's button, Windows' settings): its row follows, without rebuilding the page
            auto id = std::make_shared<UINT_PTR>(0);
            *id = UiTimer(250, [this, w_, id] { if (w_.expired()) { UiKillTimer(*id); return; } MicState m = Mic(); if (!reloading && !mics->kids.empty() && (m.muted != micShown.muted || m.id != micShown.id) && GetAsyncKeyState(VK_LBUTTON) >= 0) MicRows(); });
        }
        {   // the page keeps itself current: headphones plugged in or a Bluetooth speaker connecting shows at once, an app that starts or stops playing within two seconds.
            // Never while a button is held: rebuilding the page under a slider being dragged would end the drag.
            auto id = std::make_shared<UINT_PTR>(0); auto gen = std::make_shared<int>(AudioDeviceGen()); auto n = std::make_shared<int>(0);
            *id = UiTimer(1000, [this, w_, id, gen, n] {
                if (w_.expired()) { UiKillTimer(*id); return; }
                if (GetAsyncKeyState(VK_LBUTTON) < 0 || reloading) return;
                if (AudioDeviceGen() != *gen) { *gen = AudioDeviceGen(); Reload(250); return; }   // a moment for Windows to finish adding the device
                if (++*n % 2) return;
                AudioApps([this, w_](std::vector<AppAudio> a) { IFALIVE if (!reloading && !shownApps.empty() && AppKey(a) != shownApps && GetAsyncKeyState(VK_LBUTTON) >= 0) Reload(0); });
            });
        }
    }
    ws shownApps = L"?"; bool reloading = false;
    static ws AppKey(const std::vector<AppAudio>& a) { ws k = L"|"; for (auto& x : a) k += std::to_wstring(x.pid) + L"|"; return k; }   // which apps are in the mixer (not their volumes: those are the sliders' business)
    void Reload(int ms) {   // one at a time. Rebuilt in place, once the answers are here: a new page is empty until then, which flashed and lost the scroll
        if (reloading) return; reloading = true; GUARD
        UiOnce(ms, [this, w_] { IFALIVE AudioDevices([this, w_](std::vector<AudioDev> d) { IFALIVE AudioMics([this, w_, d](std::vector<AudioDev> mc) { IFALIVE AudioApps([this, w_, d, mc](std::vector<AppAudio> a) {
            IFALIVE reloading = false; devs = d; micDevs = mc; shownApps = AppKey(a); outputs->Clear(); mixer->Clear(); Build(d, a); }); }); }); });
    }
    std::set<ws> dupNames;
    void Build(const std::vector<AudioDev>& d, const std::vector<AppAudio>& apps) {
        dupNames.clear(); { std::map<ws, int> n; for (auto& dev : d) n[AudioShortName(dev.name)]++; for (auto& [k, c] : n) if (c > 1) dupNames.insert(k); }   // one headset listed twice (USB + Bluetooth): show the full names so they can be told apart
        for (auto& dev : d) { OutputRow(dev); if (dev.vol >= 0 && !S.mirrorDevices.empty() && (dev.def || MirrorIsOn(dev.id))) DeviceVolume(dev); }
        if (!S.mirrorDevices.empty()) {   // "Also play" is on: Bluetooth plays late by an amount Windows does not tell us (it differs per device), so it is set by ear
            auto* g = MkBox(outputs, Lay::V); g->margin = Thick(4, 6, 4, 4);
            auto* r = MkBox(g, Lay::H); auto* n = MkLabel(r, L"Bluetooth delay", FText(11.5f), Col(K::White, K::Dim)); n->fw = 100; n->va = Al::Center;
            auto* s = r->Add(new Slider()); s->star = 1; s->value = S.btLagMs / 4.f; s->va = Al::Center;
            auto* ms = MkLabel(r, Fmt(L"%d ms", S.btLagMs), FText(11.5f), Col(K::White, K::Dim)); ms->fw = 48; ms->ta = TA::Right; ms->va = Al::Center;
            s->onChange = [ms](float v, bool) { int lag = (int)lroundf(v * 4); ms->Set(Fmt(L"%d ms", lag)); MirrorSetLag(lag); };
            auto* h = MkLabel(g, L"Hear an echo between a Bluetooth speaker and a wired one? Slide until it is gone.", FText(11), Col(K::White, K::Dim)); h->wrap = true; h->margin = Thick(0, 2, 0, 0);
        }
        MicRows();
        if (apps.empty()) { auto* l = MkLabel(mixer, L"No apps are playing sound right now", FText(12), Col(K::White, K::Dim)); l->margin = Thick(4, 0, 0, 8); }
        for (auto& a : apps) AppRow(a, d);
        q->Relayout();
    }
    void MicRows() {
        micShown = Mic(); mics->Clear();
        if (micDevs.empty()) { auto* l = MkLabel(mics, L"No microphone connected", FText(12), Col(K::White, K::Dim)); l->margin = Thick(4, 0, 0, 8); }
        std::map<ws, int> n; for (auto& d : micDevs) n[AudioShortName(d.name)]++;
        for (auto& d : micDevs) {
            bool def = d.id == micShown.id, off = def && micShown.muted; ws id = d.id;
            GUARD
            auto* c = ClickCard(mics, [this, w_, id] { AudioSetDefault(id, [this, w_] { IFALIVE Reload(350); }); }, def);
            auto* row = MkBox(c, Lay::H); row->gap = 12;
            Bubble(row, off ? 0xF781 : 0xE720, off ? CardRed() : def ? SolidB(K::Accent) : SolidB(K::White, K::CardHover), def && !off ? Col(K::Black) : Col(K::White), 32);
            auto* nm = MkBox(row, Lay::V); nm->star = 1; nm->va = Al::Center; MkLabel(nm, n[AudioShortName(d.name)] > 1 ? d.name : AudioShortName(d.name), FText(13));
            if (def) MkLabel(nm, off ? L"Muted" : L"Main microphone", FText(11), Col(K::White, K::Dim));
            if (def) {
                auto* m = Pill(row, off ? L"Unmute" : L"Mute", off ? 0xE720 : 0xF781, false, [this] { AudioSetMicMute(!micShown.muted); MicRows(); });
                m->pad = Thick(9, 3, 10, 4); m->radius = 11; m->va = Al::Center; if (off) m->bg = CardRed(); m->tip = off ? L"Let apps hear the microphone again" : L"No app hears the microphone until you unmute it";
            }
            auto* radio = MkBox(row); radio->fw = radio->fh = 18; radio->radius = 9; radio->va = Al::Center; radio->borderW = def ? 5.f : 1.5f; radio->border = def ? Col(K::Accent) : Col(K::White, K::Dim); if (def) radio->bg = SolidB(K::Black);
        }
        q->Relayout();
    }
    void DeviceVolume(const AudioDev& d) {
        auto* g = MkBox(outputs, Lay::H); g->margin = Thick(4, 0, 4, 2); g->gap = 0;
        auto* n = MkLabel(g, AudioShortName(d.name), FText(11.5f), Col(K::White, K::Dim)); n->fw = 100; n->va = Al::Center;
        auto* s = g->Add(new Slider()); s->star = 1; s->value = roundf(d.vol * 100); s->va = Al::Center;
        auto* pct = MkLabel(g, Fmt(L"%d", (int)lroundf(d.vol * 100)), FText(11.5f), Col(K::White, K::Dim)); pct->fw = 34; pct->ta = TA::Right; pct->va = Al::Center;
        ws id = d.id; s->onChange = [id, pct](float v, bool) { AudioSetDeviceVolume(id, v / 100); pct->Set(Fmt(L"%d", (int)lroundf(v))); };
    }
    void OutputRow(const AudioDev& d) {
        ws id = d.id; bool head = ContainsI(d.name, L"Head") || ContainsI(d.name, L"Buds") || ContainsI(d.name, L"JBL"); bool mir = MirrorIsOn(id);
        GUARD
        auto* c = ClickCard(outputs, [this, w_, id] { if (MirrorIsOn(id)) MirrorRemove(id); SoundDeskUserPicked(); AudioSetDefault(id, [this, w_] { IFALIVE Reload(350); }); }, d.def);
        auto* row = MkBox(c, Lay::H); row->gap = 12;
        Bubble(row, head ? 0xE7F6 : 0xE7F5, d.def ? SolidB(K::Accent) : mir ? SolidB(K::Green) : SolidB(K::White, K::CardHover), d.def || mir ? Col(K::Black) : Col(K::White), 32);
        auto* nm = MkBox(row, Lay::V); nm->star = 1; nm->va = Al::Center; MkLabel(nm, dupNames.count(AudioShortName(d.name)) ? d.name : AudioShortName(d.name), FText(13));
        if (d.def) MkLabel(nm, L"Main output", FText(11), Col(K::White, K::Dim)); else if (mir) MkLabel(nm, L"Also playing here", FText(11), Col(K::White, K::Dim));
        if (!d.def) {
            auto* also = Pill(row, mir ? L"Playing too" : L"Also play", mir ? 0xE73E : 0xE710, false, [this, w_, id, mir] { MirrorSet(id, !mir); Reload(100); });
            also->pad = Thick(9, 3, 10, 4); also->radius = 11; also->va = Al::Center; if (mir) also->bg = SolidB(K::Green, 0x40); also->tip = mir ? L"Stop playing on this device too" : L"Play the same sound on this device too";
        }
        auto* radio = MkBox(row); radio->fw = radio->fh = 18; radio->radius = 9; radio->va = Al::Center; radio->borderW = d.def ? 5.f : 1.5f; radio->border = d.def ? Col(K::Accent) : Col(K::White, K::Dim); if (d.def) radio->bg = SolidB(K::Black);
    }
    void AppRow(const AppAudio& a, const std::vector<AudioDev>& d) {
        auto* c = Card(mixer); auto* row = MkBox(c, Lay::H);
        bool muted = a.muted; ws exe = a.exe; DWORD pid = a.pid;
        auto* mb = IconBtn(row, muted ? 0xE74F : 0xE767, 30, 16, {}); mb->bg = Brush{}; mb->va = Al::Start; mb->margin = Thick(0, 0, 10, 0); auto* mg = (Glyph*)mb->kids[0]; mb->tip = L"Mute";
        mb->onClick = [mg, exe, pid, muted]() mutable { muted = !muted; AudioSetAppMute(exe, pid, muted); mg->Set(muted ? 0xE74F : 0xE767); };
        auto* col = MkBox(row, Lay::V); col->star = 1;
        MkLabel(col, a.name, FText(12));
        auto* s = col->Add(new Slider()); s->value = roundf(a.vol * 100);
        auto* pct = MkLabel(row, Fmt(L"%d", (int)lroundf(a.vol * 100)), FText(11.5f), Col(K::White, K::Dim)); pct->fw = 34; pct->ta = TA::Right; pct->va = Al::Start; pct->margin = Thick(0, 18, 0, 0);
        s->onChange = [exe, pid, pct](float v, bool) { AudioSetAppVolume(exe, pid, v / 100); pct->Set(Fmt(L"%d", (int)lroundf(v))); };
        // "Plays on: <device>" chip: pick which output this app uses
        const AudioDev* cur = nullptr; for (auto& x : d) if (!a.routed.empty() && x.id == a.routed) cur = &x;
        auto* chip = MkBox(col, Lay::H); chip->ha = Al::Start; chip->radius = 10; chip->pad = Thick(8, 2, 8, 3); chip->margin = Thick(0, 2, 0, 0); chip->gap = 4; chip->hit = true; chip->tip = L"Which speakers or headphones this app plays on";
        chip->bg = cur ? SolidB(K::Accent, 0x40) : SolidB(K::White, 0x18); chip->bgHover = SolidB(K::White, 0x30);
        auto* g1 = MkGlyph(chip, cur ? 0xE7F6 : 0xE7F5, 10); g1->va = Al::Center; auto* lb = MkLabel(chip, cur ? AudioShortName(cur->name) : ws(L"Default output"), FText(11)); lb->maxW = 190; lb->va = Al::Center; auto* g2 = MkGlyph(chip, 0xE70D, 8); g2->va = Al::Center;
        std::vector<AudioDev> devs2 = d; ws routed = a.routed; GUARD
        chip->onClick = [this, w_, chip, devs2, routed, exe, pid] {
            std::vector<MenuItem> m; ws defName; for (auto& x : devs2) if (x.def) defName = L" (" + AudioShortName(x.name) + L")";
            m.push_back({L"Default output" + defName, 0, [this, w_, exe, pid] { AudioRouteApp(exe, pid, L""); IFALIVE Reload(300); }, false, false, routed.empty()});
            m.push_back({L"", 0, {}, true});
            for (auto& x : devs2) { ws id = x.id; m.push_back({AudioShortName(x.name), 0, [this, w_, exe, pid, id] { AudioRouteApp(exe, pid, id); IFALIVE Reload(300); }, false, false, routed == id}); }
            MenuShow(std::move(m), q->ScreenRect(chip), false, q->scale);
        };
    }
};
}
View* MakeWifiPage(QuickPanel* q) { return new WifiPage(q); }
View* MakeBtPage(QuickPanel* q) { return new BtPage(q); }
View* MakeSoundPage(QuickPanel* q) { return new SoundPage(q); }
View* MakeThemePage(QuickPanel* q, bool deskMode) { return new ThemePage(q, deskMode && ThemesSeparate()); }   // one colour for every app: DeskMode's colour button opens the one shared editor

// ======================================================= Screens and power (what DeskMode did, now here, in DeskMode's own look)
// DeskMode's panel, piece by piece: the big readout of each screen, the two preset cards, the power-mode strip, and one card per screen with its refresh rates.
namespace dm {
static const ThemeDef* g_t = nullptr; static float g_g = -1;   // DeskMode's own theme while a Scope is alive
Scope::Scope() { g_t = &DeskModeTheme(); g_g = DeskModeGrad(); }
Scope::~Scope() { g_t = nullptr; }
static const ThemeDef& T() { return g_t ? *g_t : CurrentTheme(); }
static float G() { return g_t ? g_g : ThemeGrad(); }
// DeskMode's colours: written as DeskMode's blues, then passed through the theme (DeskMode's own inside a Scope, else the bar's; see Raw)
D2D1_COLOR_F Raw(uint32_t rgb, int a) {
    // One rule for every theme: surfaces, overlays and text all go through the bar's theme together, so a light theme gets light panels WITH dark text
    // (White used to keep DeskMode's dark panel while its text turned dark: unreadable). Black and Glass are dark themes with white text, where DeskMode's own
    // dark blues already fit. Only the deep accent (the gradient's two blues) stays as it is on White: it is the colour, not a surface.
    // Black and Glass: neutral surfaces like the bar's (Desk 4.0: DeskMode used to keep its deep blue there, so in Glass it was the one opaque blue thing)
    const ThemeDef& t = T(); int k = t.kind; if (k != 2) return ColFor(t, rgb, a);
    float r = ((rgb >> 16) & 255) / 255.f, g = ((rgb >> 8) & 255) / 255.f, b = (rgb & 255) / 255.f, mx = std::max({r, g, b}), mn = std::min({r, g, b}), l = (mx + mn) / 2;
    float s = mx == mn ? 0 : l > 0.5f ? (mx - mn) / (2 - mx - mn) : (mx - mn) / (mx + mn);
    return s > 0.5f && l < 0.5f ? D2D1::ColorF(rgb, a / 255.f) : ColFor(t, rgb, a);
}   // DeskMode wears the bar's colour (pink, teal...); Blue and the colourless themes (Black, White, Glass) keep DeskMode's own blue
Brush Glow() {
    const ThemeDef& t = T(); if (t.soft) return SolidC(ColFor(t, K::Accent));
    auto acc = [&](uint32_t c) { return t.kind == 1 || t.kind == 3 ? D2D1::ColorF(c) : Raw(c); };   // the accent stays a colour in Black and Glass (Raw makes surfaces neutral there)
    float g = G(); auto a = acc(0x1167C4);
    return LinearB(0, 0, 1, 1, {{0, a}, {1, g < 0 ? acc(0x1FA7B9) : g == 0 ? a : FadeEnd(t, a, g, 0.002f)}});
}   // DeskMode's accent gradient
Brush Fill(int a) { return SolidC(Raw(0xFFFFFF, a)); }
View* Card(View* parent) { auto* c = MkBox(parent, Lay::V); c->bg = Fill(0x0C); c->radius = 14; c->pad = Thick(14, 12); c->borderW = 1; c->border = Raw(0xFFFFFF, 0x14); c->margin = Thick(0, 0, 0, 10); return c; }
View* Title(View* parent, const ws& t) { auto* l = MkLabel(parent, t, FText(13.5f), Col(K::White, 0xD8)); l->margin = Thick(4, 6, 0, 8); return l; }
// a strip of equal segments; the chosen one wears the gradient (DeskMode's segmented control). One pill, drawn under the labels, slides (150 ms) to the segment
// pressed the moment it is pressed, not when the page is rebuilt after the change.
// The page is rebuilt ~50 ms after a press (once Windows has applied the change), which used to cut the slide off: a rebuilt strip starts from where the old one was.
static std::map<ws, float> g_slidePos, g_cardGlow;
struct StripBox : View {
    std::vector<View*> items; float pos = -1; Brush pill; ws key;
    ~StripBox() { if (!key.empty() && pos >= 0) g_slidePos[key] = pos; }
    void PaintContent(Gfx& g) override {
        if (pos < 0 || items.empty()) return;
        int a = std::clamp((int)floorf(pos), 0, (int)items.size() - 1), b = std::min(a + 1, (int)items.size() - 1); float f = pos - a; Rf x = items[a]->rc, y = items[b]->rc;
        g.Fill({x.l + (y.l - x.l) * f, x.t + (y.t - x.t) * f, x.r + (y.r - x.r) * f, x.b + (y.b - x.b) * f}, pill, 8);
    }
};
View* Strip_(View* parent, const std::vector<ws>& items, int chosen, int cols, std::function<void(int)> pick, const ws& key) {
    auto* bg = parent->Add(new StripBox()); bg->key = key; bg->lay = Lay::Uniform; bg->cols = std::max(1, std::min((int)items.size(), cols)); bg->bg = Fill(0x0A); bg->radius = 10; bg->pad = Thick(4); bg->gap = 2;
    bg->pill = Glow(); bg->pos = (float)chosen;
    if (auto f = g_slidePos.find(key); !key.empty() && f != g_slidePos.end() && chosen >= 0 && f->second != (float)chosen) { bg->pos = f->second; Anim(bg, &bg->pos, (float)chosen, 150); }
    for (int i = 0; i < (int)items.size(); i++) {
        auto* it = MkBox(bg, Lay::Overlay); it->hit = true; it->radius = 8; it->bgHover = SolidB(K::White, 0x14); bg->items.push_back(it);
        bool roomy = items.size() <= 3 || key == L"dm-layout";   // four worded choices in one row need the three-item type and margins
        auto* l = MkLabel(it, items[i], FText(roomy ? 12.5f : 13, 500)); l->ha = l->va = Al::Center; l->ta = TA::Center; l->margin = roomy ? Thick(1, 8) : Thick(6, 8);
        it->onClick = [pick, i, bg] { if (bg->pos < 0) bg->pos = (float)i; else Anim(bg, &bg->pos, (float)i, 150); bg->Invalidate(); pick(i); };
    }
    return bg;
}
void Strip(View* parent, const std::vector<ws>& items, int chosen, int cols, std::function<void(int)> pick, const ws& key) { Strip_(parent, items, chosen, cols, std::move(pick), key); }
}
struct GlowLayer : View { ws key; ~GlowLayer() { dm::g_cardGlow[key] = opacity; } };   // a preset card's "on" layer; remembers where its fade was when the page is rebuilt
static std::map<ws, float> g_hzNow;   // the Hz number each screen's readout was showing last
struct DisplayPage : PageBase {
    DisplayPage(QuickPanel* p) : PageBase(p) {
        bg = SolidC(dm::Raw(0x202226)); radius = 0; lay = Lay::Overlay; pad = Thick(0);   // DeskMode's dark panel
        auto* glowA = MkBox(this); glowA->bg = RadialRel(0.05f, 0.0f, 0.75f, 0.32f, {{0, dm::Raw(0x1167C4, 0x80)}, {1, dm::Raw(0x1167C4, 0)}}); glowA->hit = false;   // DeskMode's two soft glows
        auto* glowB = MkBox(this); glowB->bg = RadialRel(1.0f, 1.0f, 0.8f, 0.35f, {{0, dm::Raw(0x1FA7B9, 0x5A)}, {1, dm::Raw(0x1FA7B9, 0)}}); glowB->hit = false;
        auto* col = MkBox(this, Lay::V); col->pad = Thick(18, 16, 18, 14);
        auto scr = ScreenModes(); int pm = PowerModeNow(); int plugged; bool extPlugged; ConnectedScreens(plugged, extPlugged);
        bool ext0 = std::any_of(scr.begin(), scr.end(), [](const ScreenMode& m) { return !m.internal; }); ws extName; for (auto& m : scr) if (!m.internal) extName = m.name;
        {   // DeskMode's header: the app tile (back to Quick Settings), the name, the status pills, the gear
            auto* h = MkBox(col, Lay::H); h->gap = 12; h->margin = Thick(0, 0, 0, 14);
            auto* tile = MkBox(h); tile->fw = tile->fh = 34; tile->radius = 8; tile->bg = SolidB(K::Accent); tile->hit = true; tile->va = Al::Start; tile->tip = L"Back to Quick Settings"; tile->onClick = [p] { p->Back(); };
            auto* tg = MkGlyph(tile, 0xE7F4, 17, dm::Raw(0x000000)); tg->ha = tg->va = Al::Center;
            auto* tx = MkBox(h, Lay::V); tx->star = 1;
            MkLabel(tx, L"DeskMode", FText(15, 600));
            auto* pills = MkBox(tx, Lay::H); pills->gap = 6; pills->margin = Thick(0, 5, 0, 0);
            auto pill = [&](const ws& t, bool dot) { auto* bx = MkBox(pills, Lay::H); bx->bg = dm::Fill(0x12); bx->radius = 9; bx->pad = Thick(8, 2, 9, 3); bx->gap = 6;
                if (dot) { auto* d = MkBox(bx); d->fw = d->fh = 7; d->radius = 3.5f; d->va = Al::Center; d->bg = SolidC(ext0 ? dm::Raw(0x4CC2FF) : dm::Raw(0xFFFFFF, 0x90)); }
                MkLabel(bx, t, FText(12), Col(K::White, 0xB0)); };
            pill(ext0 ? extName + L" connected" : ws(extPlugged ? L"Monitor not in use" : L"No external monitor"), true);
            SYSTEM_POWER_STATUS ps{}; GetSystemPowerStatus(&ps); bool ac = ps.ACLineStatus != 0; int pct = ps.BatteryLifePercent <= 100 ? ps.BatteryLifePercent : -1;
            pill(ws(ac ? L"Plugged in" : L"On battery") + (pct >= 0 ? Fmt(L" \u00B7 %d%%", pct) : ws()), false);
            auto* pal = IconBtn(h, 0xE790, 32, 15, [p] { p->ShowDetail(MakeThemePage(p, true), true); }); pal->bg = Brush{}; pal->va = Al::Start; pal->tip = L"DeskMode colour";
            auto* gear = IconBtn(h, 0xE713, 32, 15, [] { ClosePanels(); SettingsOpenFromApp(4); }); gear->bg = Brush{}; gear->va = Al::Start; gear->tip = L"Settings";   // the one Desk settings window, at DeskMode
        }
        // what each screen is doing, big
        auto* hero = MkBox(col, Lay::Uniform); hero->cols = std::max<int>(1, (int)scr.size()); hero->gap = 10; hero->margin = Thick(0, 4, 0, 6);
        for (auto& sc : scr) {
            auto* hc = MkBox(hero, Lay::V);
            auto* t = MkBox(hc, Lay::H); t->bg = dm::Glow(); t->radius = 14; t->pad = Thick(8, 8); t->hit = true; t->tip = L"Change its refresh rate"; t->onClick = [p] { p->ShowDetail(MakeDeskModeRates(p), true); }; t->borderW = 1.5f; t->border = Col(0x7FD3FF, 0xA0);
            auto* sp = MkBox(t, Lay::H); sp->ha = Al::Center; sp->star = 1;
            auto* n = MkLabel(sp, std::to_wstring(sc.hz), FDisp(34, 300)); n->va = Al::Center; hzr.push_back({sc.device, n, nullptr, sc.hz});
            auto* hz = MkLabel(sp, L"Hz", FText(12), Col(K::White, 0xB0)); hz->va = Al::End; hz->margin = Thick(4, 0, 0, 10);
            auto* stand = MkBox(hc); stand->fw = 34; stand->fh = 5; stand->radius = 2.5f; stand->ha = Al::Center; stand->bg = dm::Fill(0x22); stand->margin = Thick(0, 4, 0, 0);   // the monitor's little stand
            auto* nm = MkLabel(hc, sc.internal ? L"Built-in" : sc.name, FText(12), Col(K::White, 0xB0)); nm->ha = Al::Center; nm->margin = Thick(0, 6, 0, 0);
        }
        // the presets, as cards
        dm::Title(col, L"Apply a preset");
        bool atMax = !scr.empty(), atEasy = !scr.empty();
        for (auto& sc : scr) { if (sc.rates.empty()) continue; if (sc.hz != PickRate(sc, sc.internal ? S.dmMaxLaptopHz : S.dmMaxMonitorHz)) atMax = false; if (sc.hz != PickRate(sc, sc.internal ? S.dmEasyHz : S.dmEasyMonitorHz)) atEasy = false; }
        auto* pr = MkBox(col, Lay::Uniform); pr->cols = ext0 ? 3 : 2; pr->gap = 10; pr->margin = Thick(0, 0, 0, 6);
        ws maxSub, easySub;
        for (auto& sc : scr) if (!sc.rates.empty()) maxSub += (maxSub.empty() ? L"" : L" + ") + std::to_wstring(PickRate(sc, sc.internal ? S.dmMaxLaptopHz : S.dmMaxMonitorHz)); maxSub += L"Hz";
        for (auto& sc : scr) if (!sc.rates.empty()) easySub += (easySub.empty() ? L"" : L" + ") + std::to_wstring(PickRate(sc, sc.internal ? S.dmEasyHz : S.dmEasyMonitorHz)); easySub += L"Hz"; if (S.dmEasySaverOn) easySub += L" \u00B7 saver";
        Preset(pr, 0xEC4A, L"Go max", maxSub, atMax && pm == S.dmMaxMode, [this, scr] { CountPreset(0); Apply(scr, true); });
        if (ext0) {   // DeskMode's "monitor first": the monitor at its best, the built-in screen at 60
            ws firstSub; for (auto& sc : scr) if (!sc.rates.empty()) firstSub += (firstSub.empty() ? L"" : L" + ") + std::to_wstring(FirstRate(sc)); firstSub += L"Hz";
            bool atFirst = true; for (auto& sc : scr) if (!sc.rates.empty() && sc.hz != FirstRate(sc)) atFirst = false;
            ws shortName = extName.substr(0, extName.find(L' ')); if (shortName == L"Generic") shortName = L"Monitor";   // a screen that gives no name of its own is "Generic PnP Monitor"
            Preset(pr, 0xE7F4, shortName + L" first", firstSub, atFirst && !atMax && pm == S.dmMaxMode, [this] { CountPreset(1); GUARD std::thread([this, w_] { DeskModeFirst(); { auto sc_ = ScreenModes(); int pm_ = PowerModeNow(); UiPost([this, w_, sc_, pm_] { IFALIVE Sync(sc_, pm_); }); }; }).detach(); });
        }
        Preset(pr, 0xEC48, L"Go easy", easySub, atEasy && pm == S.dmEasyMode, [this, scr] { CountPreset(2); Apply(scr, false); });
        // power mode
        dm::Title(col, L"Power mode right now");
        auto* pc = dm::Card(col);
        powerStrip = (dm::StripBox*)dm::Strip_(pc, {L"Recommended", L"Better", L"Best"}, pm > 2 ? -1 : pm, 3, [this](int i) { Change({}, i); }, L"dm-power");   // -1: "Best power efficiency" has no button of its own

        { int es = EnergySaverLast() /* never ask Windows on the UI thread */; if (es >= 0) {
            auto* r = MkBox(pc, Lay::H); r->margin = Thick(2, 12, 0, 0); auto* g = MkGlyph(r, 0xEBB4, 14, Col(K::White, 0xC0)); g->va = Al::Center; g->margin = Thick(0, 0, 10, 0);
            auto* l = MkLabel(r, L"Energy saver", FText(13.5f)); l->star = 1; l->va = Al::Center;
            auto* t = r->Add(new Toggle()); esToggle = t; t->va = Al::Center; t->Set(es == 1); t->onChange = [](bool on) { std::thread([on] { EnergySaverSet(on); }).detach(); }; } }
        // the screens: each one's refresh rates and brightness, in one card (kept compact so the panel needs no scrolling)
        dm::Title(col, L"Screens");
        auto* bcard = dm::Card(col);
        if (plugged > 1) {   // extend, duplicate or one screen
            static const int ids[] = {1, 2, 4, 8}; int now = LayoutNow(), chosen = -1; for (int i = 0; i < 4; i++) if (ids[i] == now) chosen = i;
            SYSTEM_POWER_STATUS ps{}; GetSystemPowerStatus(&ps); bool laptop = !(ps.BatteryFlag & 128);
            auto* st = dm::Strip_(bcard, {laptop ? L"Laptop" : L"First", L"Duplicate", L"Extend", laptop ? L"Monitor" : L"Second"}, chosen, 4, [this](int i) {
                GUARD LayoutSwitch(ids[i], [this, w_] { IFALIVE q->ShowDetail(MakeDisplayPage(q), true); }); }, L"dm-layout");
            st->margin = Thick(0, 0, 0, 12);
        }
        auto hdr = HdrScreens();
        for (size_t si = 0; si < scr.size(); si++) {
            auto& sc = scr[si];
            auto* hh = MkBox(bcard, Lay::H); hh->margin = Thick(2, si ? 14 : 0, 0, 8);
            auto* nm = MkLabel(hh, sc.internal ? L"Built-in" : sc.name, FText(13.5f, 600)); nm->star = 1;
            for (auto& h : hdr) if (EqI(h.device, sc.device)) {   // only screens that can do HDR have the switch
                auto* l = MkLabel(hh, L"HDR", FText(12.5f), Col(K::White, 0xB0)); l->va = Al::Center; l->margin = Thick(8, 0, 8, 0);
                auto* t = hh->Add(new Toggle()); t->va = Al::Center; t->margin = Thick(0, 0, 14, 0); t->on = h.on; t->knob = h.on ? 1.f : 0.f; hdrToggles.push_back({h.device, t});   // drawn where it stands: a freshly built switch must not slide
                t->accName = L"HDR, " + nm->text;   // screen readers: the row's first text alone is just the screen's name
                t->onChange = [this, h](bool on) { GUARD std::thread([this, w_, h, on] { HdrSet(h, on); UiPost([this, w_] { IFALIVE SyncHdr(); }); }).detach(); };
                break;
            }
            { auto* rl = MkLabel(hh, Fmt(L"%d Hz", sc.hz), FText(12.5f), dm::Raw(0x7FD3FF)); for (auto& r : hzr) if (EqI(r.dev, sc.device)) r.row = rl; }
            std::vector<ws> rs; int chosen = -1; for (size_t i = 0; i < sc.rates.size(); i++) { rs.push_back(std::to_wstring(sc.rates[i])); if (sc.rates[i] == sc.hz) chosen = (int)i; }
            ws dev = sc.device; auto rates = sc.rates;
            rateStrips.push_back({sc.device, rates, (dm::StripBox*)dm::Strip_(bcard, rs, chosen, std::min<int>(8, (int)rs.size()), [this, dev, rates](int i) { CountTo(dev, rates[i]); Change({{dev, rates[i]}}, -1); }, L"dm-rate-" + dev)});
            Brightness(bcard, sc.device, L"");
        }
        if (scr.size() > 1) {   // both screens at once, keeping the gap between them (DeskMode's "both" slider)
            auto* row = MkBox(bcard, Lay::H); row->gap = 10; row->margin = Thick(2, 12, 0, 0);
            auto* l = MkLabel(row, L"Both", FText(13.5f)); l->fw = 56; l->va = Al::Center;
            auto* s = row->Add(new Slider()); s->star = 1; s->va = Al::Center; both = s; s->value = 50;
            auto* pct = MkLabel(row, L"", FText(12.5f), Col(K::White, 0xB0)); pct->fw = 40; pct->ta = TA::Right; pct->va = Al::Center; bothPct = pct;
            s->onChange = [this](float v, bool) {
                if (bothBase < 0) return;   // no screen has said its brightness yet
                float d = v - bothBase; for (auto& [dev, sl] : sliders) if (base.count(dev)) { int to = std::clamp((int)lroundf(base[dev] + d), 0, 100); BrightSet(dev, to); sl->Set((float)to); }
                bothPct->Set(Fmt(L"%d%%", (int)lroundf(v)));
            };
            BothFromBase();
        }

        for (auto& r : hzr) if (auto f = g_hzNow.find(r.dev); f != g_hzNow.end() && (int)f->second != r.shown && r.row) { int to = r.shown; r.shown = (int)f->second; r.big->Set(std::to_wstring(r.shown)); r.row->Set(Fmt(L"%d Hz", r.shown)); CountTo(r.dev, to); }   // carry on from the number the old page was showing
    }
    std::map<ws, Slider*> sliders; std::map<ws, float> base; Slider* both = nullptr; Label* bothPct = nullptr; float bothBase = -1;
    // bothBase = where the Both knob stands for the brightness in base[]: their average. Moving it shifts every screen by the same amount, keeping the gap.
    void BothFromBase() {
        if (!both || both->dragging || base.empty()) return;
        float avg = 0; for (auto& [k, b] : base) avg += b; avg /= base.size(); both->Set(avg); bothPct->Set(Fmt(L"%d%%", (int)lroundf(avg))); bothBase = avg;
    }
    static int FirstRate(const ScreenMode& s) { return PickRate(s, s.internal ? S.dmEasyHz : S.dmMaxMonitorHz); }   // what DeskModeFirst sets
    // the open page follows a charger or monitor coming or going (the panel's 2.5 s tick)
    static std::pair<ws, ws> Seen() {
        SYSTEM_POWER_STATUS ps{}; GetSystemPowerStatus(&ps); ws who = ps.ACLineStatus != 0 ? L"ac" : L"battery", hz;
        for (auto& m : Monitors()) { DEVMODEW dm{}; dm.dmSize = sizeof dm; EnumDisplaySettingsW(m.device.c_str(), ENUM_CURRENT_SETTINGS, &dm); who += L"|" + m.device; hz += std::to_wstring(dm.dmDisplayFrequency) + L"|"; }
        int n; bool ext; ConnectedScreens(n, ext); who += Fmt(L"|%d screens, layout %d", n, LayoutNow());
        for (auto& h : HdrScreens()) { who += L"|hdr " + h.device; hz += h.on ? L"H" : L"-"; }   // flipped in Windows Settings: the switch glides; a screen that gained or lost HDR: a new page
        return {who, hz};
    }
    std::pair<ws, ws> seen = Seen();
    void Tick() {
        if (both && both->dragging) return; for (auto& [dev, sl] : sliders) if (sl->dragging) return;
        auto now = Seen(); if (now == seen) return;
        if (now.first != seen.first) { q->ShowDetail(MakeDisplayPage(q), true); return; }
        seen = now; Sync(ScreenModes(), PowerModeNow());
    }
    void Brightness(View* card, const ws& dev, const ws& label) {   // the screen's brightness (the monitor over DDC/CI, like DeskMode), greyed when the screen doesn't allow it
        auto* row = MkBox(card, Lay::H); row->gap = 10; row->margin = Thick(2, 8, 0, 0);
        if (label.empty()) { auto* gl = MkGlyph(row, 0xE706, 15, Col(K::White, 0xC0)); gl->va = Al::Center; } else { auto* g = MkLabel(row, label, FText(13)); g->fw = 56; g->va = Al::Center; }
        auto* s = row->Add(new Slider()); s->star = 1; s->va = Al::Center; s->enabled = false; s->opacity = 0.5f;
        auto* pct = MkLabel(row, L"", FText(12.5f), Col(K::White, 0xB0)); pct->fw = 40; pct->ta = TA::Right; pct->va = Al::Center;
        sliders[dev] = s;
        // The page is rebuilt after every DeskMode press and the monitor answers over DDC/CI only a moment later: start from what it said last time,
        // or its slider blinks grey and empty on each press (2026-12-13).
        static std::map<ws, std::pair<bool, int>> last; if (auto it = last.find(dev); it != last.end()) { s->enabled = it->second.first; s->opacity = it->second.first ? 1.f : 0.5f; if (it->second.second >= 0) { s->value = (float)it->second.second; pct->Set(Fmt(L"%d%%", it->second.second)); base[dev] = (float)it->second.second; } }
        s->onChange = [this, dev, pct](float v, bool) { BrightSet(dev, (int)lroundf(v)); pct->Set(Fmt(L"%d%%", (int)lroundf(v))); base[dev] = v; BothFromBase(); };
        Mon m{}; bool found = false; for (auto& x : Monitors()) { MONITORINFOEXW mi{}; mi.cbSize = sizeof mi; if (GetMonitorInfoW(x.h, &mi) && EqI(mi.szDevice, dev)) { m = x; found = true; } }
        if (!found) return;
        GUARD BrightOpen(m, [this, w_, s, pct, dev](bool ok, int v) {
            last[dev] = {ok, v}; IFALIVE s->enabled = ok; s->opacity = ok ? 1.f : 0.5f; if (v >= 0) { s->Set((float)v); pct->Set(Fmt(L"%d%%", v)); base[dev] = (float)v; }
            BothFromBase();
            Invalidate();
        });
    }
    void Preset(View* parent, wchar_t glyph, const ws& title, const ws& sub, bool on, std::function<void()> fn) {
        auto* c = MkBox(parent, Lay::Overlay); c->hit = true; c->radius = 14; c->borderW = 1; c->border = Col(K::White, 0x1C); c->bg = dm::Fill(0x0C); c->bgHover = dm::Fill(0x18);
        auto* hl = c->Add(new GlowLayer()); hl->key = title; hl->bg = dm::Glow(); hl->radius = 14; hl->borderW = 1; hl->border = Col(K::White, 0x60); hl->hit = false; hl->opacity = on ? 1.f : 0.f;
        if (auto f = dm::g_cardGlow.find(title); f != dm::g_cardGlow.end() && f->second != hl->opacity) { float to = hl->opacity; hl->opacity = f->second; Anim(hl, &hl->opacity, to, 110); }   // the "on" look is a layer that glides in
        int idx = (int)presetHl.size(); presetHl.push_back(hl);
        c->onClick = [this, idx, fn = std::move(fn)] { for (int j = 0; j < (int)presetHl.size(); j++) Anim(presetHl[j], &presetHl[j]->opacity, j == idx ? 1.f : 0.f, 110); fn(); };
        auto* in = MkBox(c, Lay::V); in->pad = Thick(12, 10);
        auto* disc = MkBox(in); disc->fw = disc->fh = 32; disc->radius = 16; disc->ha = Al::Start; disc->bg = SolidB(K::White, 0x20);
        auto* g = MkGlyph(disc, glyph, 16); g->ha = g->va = Al::Center;
        auto* t = MkLabel(in, title, FText(14.5f, 600)); t->margin = Thick(0, 8, 0, 1);
        MkLabel(in, sub, FText(12), Col(K::White, 0xB0));
    }
    std::vector<View*> presetHl; dm::StripBox* powerStrip = nullptr; Toggle* esToggle = nullptr;
    struct RateStrip { ws dev; std::vector<int> rates; dm::StripBox* box; }; std::vector<RateStrip> rateStrips;
    std::vector<std::pair<ws, Toggle*>> hdrToggles;
    void SyncHdr() { for (auto& h : HdrScreens()) for (auto& [dev, t] : hdrToggles) if (EqI(dev, h.device)) t->Set(h.on); }   // what Windows says, also when it refused
    // After a change has landed the page is brought up to date in place (it used to be thrown away and rebuilt, which flashed): every highlight glides to what Windows now says.
    void Sync(const std::vector<ScreenMode>& scr, int pm) {
        if (scr.size() != hzr.size()) { q->ShowDetail(MakeDisplayPage(q), true); return; }   // a screen came or went: a different page
        auto glide = [](dm::StripBox* b, int i) { if (i < 0) return; if (b->pos < 0) b->pos = (float)i; else Anim(b, &b->pos, (float)i, 150); b->Invalidate(); };
        bool atMax = !scr.empty(), atEasy = !scr.empty(), atFirst = true;
        for (auto& sc : scr) {
            CountTo(sc.device, sc.hz);
            for (auto& r : rateStrips) if (EqI(r.dev, sc.device)) { int k = -1; for (size_t i = 0; i < r.rates.size(); i++) if (r.rates[i] == sc.hz) k = (int)i; glide(r.box, k); }
            if (sc.rates.empty()) continue;
            if (sc.hz != PickRate(sc, sc.internal ? S.dmMaxLaptopHz : S.dmMaxMonitorHz)) atMax = false; if (sc.hz != PickRate(sc, sc.internal ? S.dmEasyHz : S.dmEasyMonitorHz)) atEasy = false;
            if (sc.hz != FirstRate(sc)) atFirst = false;
        }
        if (powerStrip) glide(powerStrip, pm > 2 ? -1 : pm);
        bool ext = std::any_of(scr.begin(), scr.end(), [](const ScreenMode& m) { return !m.internal; });
        std::vector<bool> on; on.push_back(atMax && pm == S.dmMaxMode); if (ext) on.push_back(atFirst && !atMax && pm == S.dmMaxMode); on.push_back(atEasy && pm == S.dmEasyMode);
        for (size_t i = 0; i < presetHl.size() && i < on.size(); i++) Anim(presetHl[i], &presetHl[i]->opacity, on[i] ? 1.f : 0.f, 110);
        int es = EnergySaverLast(); if (es >= 0 && esToggle) esToggle->Set(es == 1);
        SyncHdr();
    }
    // The refresh readouts count to the new rate over ~110 ms from the moment of the press (the change itself takes a while to land), so the rate never just jumps.
    struct HzRead { ws dev; Label* big; Label* row; int shown; }; std::vector<HzRead> hzr;
    void CountTo(const ws& dev, int to) {
        for (auto& r : hzr) if (EqI(r.dev, dev) && r.shown != to) {
            GUARD size_t k = &r - hzr.data(); int from = r.shown; r.shown = to;
            AnimFn(q, 110, Ease::CubicOut, [this, w_, k, from, to](float t) { IFALIVE int v = (int)lroundf(from + (to - from) * t); g_hzNow[hzr[k].dev] = (float)v; hzr[k].big->Set(std::to_wstring(v)); hzr[k].row->Set(Fmt(L"%d Hz", v)); });
        }
    }
    void CountPreset(int kind) {   // 0 Go max, 1 monitor first, 2 Go easy: the rates DeskModeGo / DeskModeFirst are about to set
        for (auto& sc : ScreenModes()) if (!sc.rates.empty()) CountTo(sc.device, PickRate(sc, kind == 0 ? (sc.internal ? S.dmMaxLaptopHz : S.dmMaxMonitorHz) : kind == 1 ? (sc.internal ? S.dmEasyHz : S.dmMaxMonitorHz) : (sc.internal ? S.dmEasyHz : S.dmEasyMonitorHz)));
    }
    void Apply(const std::vector<ScreenMode>&, bool max) { GUARD std::thread([this, w_, max] { DeskModeGo(max); { auto sc_ = ScreenModes(); int pm_ = PowerModeNow(); UiPost([this, w_, sc_, pm_] { IFALIVE Sync(sc_, pm_); }); }; }).detach(); }
    void Change(std::vector<std::pair<ws, int>> want, int mode) {
        GUARD std::thread([this, w_, want, mode] {
            if (mode >= 0) SetPowerModeNow(mode);   // the power mode first: Windows reshuffles the screens when it changes
            if (!want.empty()) SetScreenRates(want);
            { auto sc_ = ScreenModes(); int pm_ = PowerModeNow(); UiPost([this, w_, sc_, pm_] { IFALIVE Sync(sc_, pm_); }); };
        }).detach();
    }
};
void DeskModePageTick(View* page) { if (auto* d = dynamic_cast<DisplayPage*>(page)) { dm::Scope s; d->Tick(); } }
View* MakeDisplayPage(QuickPanel* q) { dm::Scope s; return new DisplayPage(q); }   // in DeskMode's own colour

// Each screen's refresh rates (a tap on a screen in DeskMode's panel)
struct DeskModeRates : PageBase {
    DeskModeRates(QuickPanel* p) : PageBase(p) {
        bg = SolidC(dm::Raw(0x202226)); radius = 0;
        auto* h = MkBox(this, Lay::H); h->gap = 10; h->margin = Thick(0, 0, 0, 6);
        auto* bk = IconBtn(h, 0xE72B, 32, 14, [p] { p->ShowDetail(MakeDisplayPage(p), true); }); bk->bg = Brush{}; bk->tip = L"Back";
        auto* t = MkLabel(h, L"Refresh rate", FText(17, 600)); t->va = Al::Center;
        for (auto& sc : ScreenModes()) {
            auto* c = dm::Card(this);
            auto* hh = MkBox(c, Lay::H); hh->margin = Thick(0, 0, 0, 10);
            auto* nm = MkLabel(hh, sc.internal ? L"Built-in" : sc.name, FText(14, 600)); nm->star = 1;
            MkLabel(hh, Fmt(L"%d Hz", sc.hz), FText(13), dm::Raw(0x7FD3FF));
            std::vector<ws> rs; int chosen = -1; for (size_t i = 0; i < sc.rates.size(); i++) { rs.push_back(std::to_wstring(sc.rates[i])); if (sc.rates[i] == sc.hz) chosen = (int)i; }
            ws dev = sc.device; auto rates = sc.rates;
            dm::Strip(c, rs, chosen, std::min<int>(8, (int)rs.size()), [this, dev, rates](int i) {
                GUARD std::thread([this, w_, dev, rates, i] { SetScreenRates({{dev, rates[i]}}); UiPost([this, w_] { IFALIVE q->ShowDetail(MakeDeskModeRates(q), true); }); }).detach(); });
        }
        bool anyInt = false, anyExt = false; for (auto& sc : ScreenModes()) (sc.internal ? anyInt : anyExt) = true;
        auto* note = MkLabel(this, anyInt && anyExt ? L"The built-in screen changes smoothly. A monitor goes dark for a moment on each change." : anyExt ? L"A monitor goes dark for a moment on each change." : L"The built-in screen changes smoothly, without going dark.", FText(11.5f), Col(K::White, 0xA0)); note->wrap = true; note->margin = Thick(4, 2, 0, 0);
    }
};
View* MakeDeskModeRates(QuickPanel* q) { dm::Scope s; return new DeskModeRates(q); }   // DeskMode's own colour, like the page it opens from

// DeskMode's Settings page, in the same panel and the same look: what Go max and Go easy set, and what DeskMode does by itself.
struct DeskModeSettings : PageBase {
    DeskModeSettings(QuickPanel* p) : PageBase(p) {
        bg = SolidC(dm::Raw(0x202226)); radius = 0;
        auto* h = MkBox(this, Lay::H); h->gap = 10; h->margin = Thick(0, 0, 0, 6);
        auto* bk = IconBtn(h, 0xE72B, 32, 14, [p] { p->ShowDetail(MakeDisplayPage(p), true); }); bk->bg = Brush{}; bk->tip = L"Back";
        auto* t = MkLabel(h, L"Settings", FText(17, 600)); t->va = Al::Center;
        auto* sub = MkLabel(this, L"Everything here applies as soon as you change it.", FText(12), Col(K::White, 0xA0)); sub->margin = Thick(4, 0, 0, 4);
        auto scr = ScreenModes(); std::vector<int> lap, mon; for (auto& s : scr) { if (s.internal) lap = s.rates; else for (int r : s.rates) if (std::find(mon.begin(), mon.end(), r) == mon.end()) mon.push_back(r); }   // every monitor's rates, not just the last one's
        std::sort(mon.begin(), mon.end());
        auto rateStrip = [&](View* c, const ws& label, const std::vector<int>& rates, int* val, bool withMax) {
            if (rates.empty()) return; auto* l = MkLabel(c, label, FText(12.5f), Col(K::White, 0xB0)); l->margin = Thick(2, 8, 0, 6);
            std::vector<ws> items; std::vector<int> vals; if (withMax) { items.push_back(L"Max"); vals.push_back(0); } for (int r : rates) { items.push_back(std::to_wstring(r)); vals.push_back(r); }
            int chosen = 0; for (size_t i = 0; i < vals.size(); i++) if (vals[i] == *val) chosen = (int)i;
            dm::Strip(c, items, chosen, 5, [this, val, vals](int i) { *val = vals[i]; SaveSettingsSoon(); Reload(); });
        };
        auto modeStrip = [&](View* c, int* val) { auto* l = MkLabel(c, L"Power mode", FText(12.5f), Col(K::White, 0xB0)); l->margin = Thick(2, 10, 0, 6);
            dm::Strip(c, {L"Recommended", L"Better", L"Best"}, *val, 3, [this, val](int i) { *val = i; SaveSettingsSoon(); Reload(); }); };
        auto sw = [&](View* c, const ws& text, bool* val) {
            auto* r = MkBox(c, Lay::H); r->margin = Thick(2, 10, 0, 0); auto* l = MkLabel(r, text, FText(13)); l->star = 1; l->wrap = true; l->va = Al::Center;
            auto* tg = r->Add(new Toggle()); tg->va = Al::Center; tg->Set(*val); tg->onChange = [val](bool on) { *val = on; SaveSettingsSoon(); }; };
        dm::Title(this, L"\u201CGo max\u201D"); auto* c1 = dm::Card(this);
        auto* d1 = MkLabel(c1, L"What the Go max button (and Ctrl+Alt+M) sets. \u201CMax\u201D uses the best refresh rate each screen offers.", FText(12), Col(K::White, 0xB0)); d1->wrap = true;
        rateStrip(c1, L"Built-in screen", lap, &S.dmMaxLaptopHz, true); rateStrip(c1, L"Monitor", mon, &S.dmMaxMonitorHz, true); modeStrip(c1, &S.dmMaxMode); sw(c1, L"Turn Energy saver off", &S.dmMaxSaverOff);
        dm::Title(this, L"\u201CGo easy\u201D"); auto* c2 = dm::Card(this);
        auto* d2 = MkLabel(c2, L"What the Go easy button (and Ctrl+Alt+B) sets: a gentle refresh rate for each screen, for battery life and quiet fans.", FText(12), Col(K::White, 0xB0)); d2->wrap = true;
        rateStrip(c2, L"Built-in screen", lap, &S.dmEasyHz, false); rateStrip(c2, L"Monitor", mon, &S.dmEasyMonitorHz, false); modeStrip(c2, &S.dmEasyMode); sw(c2, L"Turn Energy saver on", &S.dmEasySaverOn);
        dm::Title(this, L"By itself"); auto* c3 = dm::Card(this);
        sw(c3, L"Go max when a monitor and the charger are connected", &S.dmAutoMax);
        sw(c3, L"Go back to how things were when the PC runs on battery or the monitor is unplugged", &S.dmRestore);
        sw(c3, L"Leave screen modes alone while a full-screen game is up", &S.dmGameLock);
        sw(c3, L"Stay awake at your desk: with a monitor and the charger, no sleep, screen stays on, lid does nothing", &S.dmStayAwake);
        dm::Title(this, L"Shortcuts"); auto* c4 = dm::Card(this);
        auto* k = MkLabel(c4, L"Ctrl+Alt+D the panel \u00B7 M Go max \u00B7 B Go easy \u00B7 F the window in front without its frame (borderless)", FText(12.5f), Col(K::White, 0xC0)); k->wrap = true;
    }
    void Reload() { GUARD UiOnce(0, [this, w_] { IFALIVE q->ShowDetail(MakeDeskModeSettings(q), true); }); }
};
View* MakeDeskModeSettings(QuickPanel* q) { dm::Scope s; return new DeskModeSettings(q); }

// the colour picker's rules, for the self-test (core.h)
float LightStart(const ThemeDef& cur) { return LightStartOf(cur); }
ws ColourIdOf(float t, const ws& base, bool moved, float hue, float fade, float sat) { return ColourIdFrom(t, base, moved, hue, fade, sat, 0, -1); }
