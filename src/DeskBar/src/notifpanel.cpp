#include "pch.h"
#include "flyout.h"
#include "widgets.h"
#include "bar.h"
#include <unknwn.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.UI.Notifications.h>
#include <winrt/Windows.UI.Notifications.Management.h>
#include <winrt/Windows.Data.Xml.Dom.h>
#include <ctime>
#include <sstream>

// Notifications centre: Windows' own notification list (UserNotificationListener, allowed for unpackaged apps on this PC), in DeskBar's look.
// - History = what Windows holds for the account; Clear / the x remove from Windows' own list too, so the two never disagree.
// - Live: the listener's change event refreshes at once; a slow poll is the backup if the event never comes.
// - Click a row: the sending app opens (shell:AppsFolder\<AppUserModelId>) and the notification is removed, as Windows does.
// - Windows' own popup banner is NOT touched here: that part is a separate question (see the notes for the popup probe).
using namespace winrt::Windows::UI::Notifications;
using namespace winrt::Windows::UI::Notifications::Management;

namespace {
struct NItem { uint32_t id = 0; ws app, aumid, title, body; int64_t at = 0; ws exe; };   // exe: the sending app's program, for the dot
std::vector<NItem> g_items; int g_access = 0;   // 0 asking, 1 allowed, -1 not allowed
std::function<void()> g_changed;                 // the panel, while it is open
std::set<uint32_t> g_gone;                       // UI thread: dismissed here; a list read while Windows is still removing them must not bring them back
std::atomic<bool> g_started{false}; std::atomic<uint64_t> g_lastEvent{0};

void Refresh();
// The program behind an AppUserModelId (a desktop app's Start entry names it); empty for Store apps and unknown ids. Blocking: workers only.
ws ExeOfAumid(const ws& a) {
    static std::mutex mu; static std::map<ws, ws> cache;
    if (a.empty() || a.find(L'!') != ws::npos) return {};
    { std::lock_guard<std::mutex> l(mu); auto it = cache.find(a); if (it != cache.end()) return it->second; }
    static const PROPERTYKEY kTarget = {{0xB9B4B3FC, 0x2B51, 0x4A42, {0xB5, 0xD8, 0x32, 0x41, 0x46, 0xAF, 0xCF, 0x25}}, 2};   // System.Link.TargetParsingPath
    ws r; ComPtr<IShellItem2> item;
    if (SUCCEEDED(SHCreateItemFromParsingName((L"shell:AppsFolder\\" + a).c_str(), nullptr, IID_PPV_ARGS(&item)))) { PWSTR p = nullptr; if (SUCCEEDED(item->GetString(kTarget, &p)) && p) { r = p; CoTaskMemFree(p); } }
    if (r.empty() && a.size() > 4 && EqI(a.substr(a.size() - 4), L".exe")) r = a;
    std::lock_guard<std::mutex> l(mu); cache[a] = r; return r;
}
// Is this button the app that sent it? By id first, then by program, then by name. A web app in its own window (Chrome's "_crx_" ids) only matches by id or name.
bool DotMatches(const NItem& n, const Entry& e) {
    bool packaged = n.aumid.find(L'!') != ws::npos; ws family = packaged ? n.aumid.substr(0, n.aumid.find(L'!')) : ws();
    if (!n.aumid.empty()) {
        if (EqI(e.pin.aumid, n.aumid)) return true;
        for (auto& w : e.wins) if (EqI(w.aumid, n.aumid) || (packaged && w.aumid.empty() && EqI(w.family, family))) return true;
    }
    ws file = FileNameOf(n.exe); bool generic = false; for (auto* g : {L"update.exe", L"explorer.exe", L"applicationframehost.exe", L"rundll32.exe", L"svchost.exe"}) generic |= EqI(file, g);
    auto webApp = [](const ws& id) { return id.find(L"_crx_") != ws::npos; };
    if (!file.empty() && !generic) {
        if (!e.pin.exe.empty() && !webApp(e.pin.aumid) && EqI(FileNameOf(e.pin.exe), file)) return true;
        for (auto& w : e.wins) if (!webApp(w.aumid) && EqI(FileNameOf(w.exe), file)) return true;
    }
    if (!n.app.empty()) { if (EqI(e.name, n.app)) return true; for (auto& w : e.wins) if (EqI(StemOf(w.exe), n.app)) return true; }
    return false;
}
std::set<uint32_t> g_seen;   // notifications whose app has been in front since they arrived: no dot for those
std::set<uint32_t> g_saved;  // what notif-seen.txt holds: kept only in memory, every waiting one got its dot back after a restart
void LoadSeen(const ws& path) { std::string s; if (!ReadAll(path, s)) return; std::istringstream in(s); for (uint32_t id; in >> id;) g_seen.insert(id); g_saved = g_seen; }
void SaveSeen(const ws& path) { if (g_seen == g_saved) return; std::string s; for (auto id : g_seen) s += std::to_string(id) + "\n"; if (WriteAtomic(path, s)) g_saved = g_seen; }
// The dot rule for one button: opening the app marks what it has sent as seen.
bool DotFor(const Entry& e, bool active) {
    bool dot = false;
    for (auto& n : g_items) { if (g_seen.count(n.id) || !DotMatches(n, e)) continue; if (active) g_seen.insert(n.id); else dot = true; }
    return dot;
}
// UI thread: a list just read from Windows.
void Take(std::vector<NItem> v) {
    std::erase_if(v, [](const NItem& n) { return g_gone.count(n.id) != 0; });
    bool same = v.size() == g_items.size(); for (size_t i = 0; same && i < v.size(); i++) same = v[i].id == g_items[i].id;
    if (same && g_access == 1) return;
    g_items = std::move(v); g_access = 1; Refresh();
}
// Runs on a worker (the listener's calls block): re-reads the list, hands it to the UI thread only when it changed.
void Fetch() {
    try {
        auto list = UserNotificationListener::Current().GetNotificationsAsync(NotificationKinds::Toast).get();
        std::vector<NItem> v;
        for (auto un : list) {
            NItem it; it.id = un.Id(); it.at = (int64_t)winrt::clock::to_time_t(un.CreationTime());
            try { it.app = std::wstring(un.AppInfo().DisplayInfo().DisplayName()); it.aumid = std::wstring(un.AppInfo().AppUserModelId()); } catch (...) {}
            try {
                auto vis = un.Notification().Visual(); auto b = vis.GetBinding(KnownNotificationBindings::ToastGeneric());
                if (!b && vis.Bindings().Size()) b = vis.Bindings().GetAt(0);
                if (b) { int i = 0; for (auto t : b.GetTextElements()) { ws s = std::wstring(t.Text()); if (!i++) it.title = s; else it.body += (it.body.empty() ? L"" : L"  ") + s; } }
            } catch (...) {}
            it.exe = ExeOfAumid(it.aumid);
            v.push_back(std::move(it));
        }
        std::sort(v.begin(), v.end(), [](const NItem& a, const NItem& b) { return a.at > b.at; });
        UiPost([v = std::move(v)]() mutable { Take(std::move(v)); });
    } catch (winrt::hresult_error const& e) { Log(L"notifications: list failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); } catch (...) {}
}
void Worker(std::function<void()> f) {
    std::thread([f] {
        try { winrt::init_apartment(winrt::apartment_type::multi_threaded); } catch (...) {}
        try { f(); } catch (winrt::hresult_error const& e) { Log(L"notifications: call failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); } catch (...) { Log(L"notifications: call failed"); }
    }).detach();
}

ws Age(int64_t at) {
    int64_t s = (int64_t)time(nullptr) - at; if (s < 60) return L"Just now";
    if (s < 3600) return Fmt(L"%d min ago", (int)(s / 60)); if (s < 86400) return Fmt(L"%d h ago", (int)(s / 3600)); return Fmt(L"%d d ago", (int)(s / 86400));
}
uint64_t g_lastAction = 0;   // when we last removed something: Windows may take the focus for a moment (see OnOpen)
void Refresh() { for (auto* b : AllBars()) { b->UpdateStatus(); b->Invalidate(); } NotifDotsSync(); if (g_changed) g_changed(); }
// The list changes on screen at once (Windows confirms by the next read); ClearNotifications() itself fails in this exe (0x80070490 "Element not found", proven in the log and from PowerShell), so "Clear all" removes each id.
void DropLocal(const std::vector<uint32_t>& ids) { g_items.erase(std::remove_if(g_items.begin(), g_items.end(), [&](const NItem& n) { return std::find(ids.begin(), ids.end(), n.id) != ids.end(); }), g_items.end()); Refresh(); }
void RemoveIds(std::vector<uint32_t> ids) {
    g_lastAction = Now(); Log(L"notifications: remove %d", (int)ids.size()); g_gone.insert(ids.begin(), ids.end()); DropLocal(ids);
    Worker([ids] {
        auto l = UserNotificationListener::Current(); int ok = 0;
        for (auto id : ids) try { l.RemoveNotification(id); ok++; } catch (winrt::hresult_error const& e) { Log(L"notifications: remove %u failed 0x%08X %s", id, (unsigned)e.code().value, e.message().c_str()); UiPost([id] { g_gone.erase(id); }); }   // still there: show it again
        Log(L"notifications: removed %d of %d", ok, (int)ids.size()); Fetch();
    });
}
void RemoveOne(uint32_t id) { RemoveIds({id}); }
void RemoveAll() { std::vector<uint32_t> ids; for (auto& n : g_items) ids.push_back(n.id); RemoveIds(ids); }
}

bool NotifKeyIsOurs(UINT vk, bool winDown, bool ctrl, bool alt, bool shift, bool on) { return on && winDown && vk == 'N' && !ctrl && !alt && !shift; }
int NotifCount() { return (int)g_items.size(); }
void NotifDotsSync() {
    if (g_access == 1) std::erase_if(g_seen, [](uint32_t id) { return std::none_of(g_items.begin(), g_items.end(), [id](const NItem& n) { return n.id == id; }); });   // not before the first list: it would forget what the file holds
    // Every bar's button for an app gets the same answer, and "in front" on one of them counts for all.
    std::set<ws> front; for (auto* b : AllBars()) for (auto* t : b->btns) if (t->active) front.insert(t->e.key);
    for (auto* b : AllBars()) for (auto* t : b->btns) {
        bool active = front.count(t->e.key) != 0;
        bool dot = (S.notifDot || active) && DotFor(t->e, active) && S.notifDot;   // what you have opened is noted with the switch off too, so switching it on doesn't dot it
        if (dot != t->dot) { t->dot = dot; t->Invalidate(); Log(L"notification dot %s: %s", dot ? L"on" : L"off", t->e.name.c_str()); }
    }
    if (g_started && g_access == 1) SaveSeen(DataPath(L"notif-seen.txt"));   // g_started: never from the self-test
}
void NotifStart() {
    if (g_started.exchange(true)) return;
    LoadSeen(DataPath(L"notif-seen.txt"));
    Worker([] {
        UserNotificationListener l{nullptr};
        for (bool said = false;; Sleep(5000)) {   // refused (switched off in Windows' settings, or not ready at sign-in): keep looking, no restart needed
            try {
                l = UserNotificationListener::Current(); auto st = l.GetAccessStatus();
                if (st == UserNotificationListenerAccessStatus::Unspecified) st = l.RequestAccessAsync().get();
                if (st == UserNotificationListenerAccessStatus::Allowed) break;
                if (!said) Log(L"notifications: listener access %d", (int)st);
            } catch (winrt::hresult_error const& e) { if (!said) Log(L"notifications: access check failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); }
            if (!said) { said = true; UiPost([] { g_access = -1; if (g_changed) g_changed(); }); }
        }
        try { l.NotificationChanged([](auto&&, auto&&) { g_lastEvent = Now(); Worker([] { Fetch(); }); }); } catch (...) { Log(L"notifications: no change event, polling only"); }
        for (;;) { Fetch(); Sleep(5000); }   // shortcut: a 5 s poll behind the event; drop it if the log shows the event always arrives
    });
}

namespace {
struct NotifPanel : Flyout {
    View* list = nullptr; Scroll* scroll = nullptr; View* clearAll = nullptr;
    NotifPanel() : Flyout(Panel::Notif, 360, true) {
        fixedH = 440;
        auto* head = MkBox(root, Lay::H); head->margin = Thick(20, 16, 12, 10); head->gap = 6;
        auto* t = MkLabel(head, L"Notifications", FDisp(20, 600)); t->star = 1; t->va = Al::Center;
        clearAll = Pill(head, L"Clear all", 0xE74D, false, [] { RemoveAll(); }); clearAll->va = Al::Center; clearAll->tip = L"Remove every notification";
        scroll = root->Add(new Scroll()); scroll->star = 1; scroll->margin = Thick(8, 0, 8, 8);
        list = MkBox(nullptr, Lay::V); list->pad = Thick(4, 0, 4, 8); list->gap = 4; scroll->content = scroll->Add(list);
    }
    void Row(const NItem& it) {
        uint32_t id = it.id; ws aumid = it.aumid;
        auto* r = MkBox(list, Lay::H); r->radius = 10; r->pad = Thick(12, 8, 6, 8); r->gap = 4; r->hit = true; r->minH = 56;
        r->bg = SolidB(K::White, K::Card); r->bgHover = SolidB(K::White, K::CardHover); r->bgPress = SolidB(K::White, 0x10);
        r->accName = it.app + L": " + it.title + L" " + ClipPreview(it.body, 120);
        auto* tx = MkBox(r, Lay::V); tx->star = 1; tx->va = Al::Center; tx->gap = 2;
        MkLabel(tx, it.app + (it.at ? L"  \u00B7  " + Age(it.at) : ws()), FText(11), Col(K::White, K::Dim));
        if (!it.title.empty()) { auto* l = MkLabel(tx, ClipPreview(it.title, 90), FText(13, 600)); l->wrap = true; }
        if (!it.body.empty()) { auto* l = MkLabel(tx, ClipPreview(it.body, 160), FText(12.5f), Col(K::White, K::Dim)); l->wrap = true; }
        auto* del = IconBtn(r, 0xE711, 36, 12, [id] { RemoveOne(id); }); del->bg = Brush{}; del->va = Al::Center; del->tip = L"Dismiss"; del->accName = L"Dismiss notification";
        r->onClick = [this, id, aumid] { Log(L"notifications: row click %u", id); Close(); if (!aumid.empty()) Launch(L"shell:AppsFolder\\" + aumid); RemoveOne(id); };
    }
    void Render() {
        list->Clear(); clearAll->Show(!g_items.empty());
        for (auto& it : g_items) Row(it);
        if (g_items.empty()) {
            ws m = g_access < 0 ? L"Windows is not letting DeskBar read notifications. Turn it on in Settings > System > Notifications." : g_access == 0 ? L"Loading\u2026" : L"No new notifications.";
            auto* l = MkLabel(list, m, FText(13), Col(K::White, K::Dim)); l->wrap = true; l->margin = Thick(12, 12, 12, 0);
        }
        Relayout();
    }
    void OnOpen() override {
        onDeactivate = [this] {   // removing a notification can make Windows take the focus for a moment: that must not close the list (you want to dismiss several in a row); a click elsewhere still closes it (Flyout's own poll)
            bool mine = Now() - g_lastAction < 1500; Log(L"notifications: panel lost focus%s", mine ? L" right after a removal, kept open" : L"");
            if (shown && !hiding && !keepOpen && !mine) Close();
        };
        g_changed = [this] { if (shown) Render(); }; Render(); scroll->ScrollTo(0, false); }
    void OnClose() override { g_changed = nullptr; list->Clear(); }
};
}
Flyout* MakeNotifPanel() { return new NotifPanel(); }

bool NotifSelfTest(ws& detail) {
    ws bad, rt; auto expect = [&](bool ok, const wchar_t* what) { if (!ok && bad.empty()) bad = what; };
    expect(NotifKeyIsOurs('N', true, false, false, false, true) && !NotifKeyIsOurs('N', false, false, false, false, true) && !NotifKeyIsOurs('N', true, true, false, false, true)
           && !NotifKeyIsOurs('N', true, false, false, true, true) && !NotifKeyIsOurs('N', true, false, false, false, false) && !NotifKeyIsOurs('V', true, false, false, false, true), L"Win+N and only Win+N");
    expect(Age((int64_t)time(nullptr)) == L"Just now" && Age((int64_t)time(nullptr) - 7200) == L"2 h ago", L"age text");
    auto keep = g_items; int keepAccess = g_access;
    g_access = 1; g_items.clear();
    for (int i = 0; i < 30; i++) { NItem n; n.id = i + 1; n.app = L"App"; n.title = L"Title"; n.body = ws(300, L'x'); n.at = (int64_t)time(nullptr) - i * 100; g_items.push_back(n); }
    {
        std::unique_ptr<NotifPanel> p(new NotifPanel()); p->Render();
        expect(p->list->kids.size() == 30 && p->clearAll->visible, L"panel lists every notification");
        float h = std::min(p->fixedH, p->root->Measure({p->widthDip, 1e5f}).h); expect(h <= 664.5f, L"panel fits 150% 1080p");
        bool named = true; std::function<void(View*)> walk = [&](View* v) { if (v->visible && v->Clickable() && AccNameOf(v).empty()) named = false; for (auto* k : v->kids) walk(k); }; walk(p->root);
        expect(named, L"every button has a name for screen readers");
        g_changed = [&] { p->Render(); }; DropLocal({1, 2}); expect(p->list->kids.size() == 28 && g_items.size() == 28, L"removing from the list shows at once"); g_changed = nullptr;
        DropLocal([] { std::vector<uint32_t> v; for (auto& n : g_items) v.push_back(n.id); return v; }()); p->Render(); expect(p->list->kids.size() == 1 && !p->clearAll->visible, L"empty: one message, no Clear all");
    }
    {   // the dot: which button a notification belongs to, and when it counts as seen
        auto seenKeep = g_seen; g_seen.clear();
        auto win = [](const wchar_t* exe, const wchar_t* aumid = L"", const wchar_t* family = L"") { WinInfo w; w.exe = exe; w.aumid = aumid; w.family = family; return w; };
        Entry chat; chat.key = L"chat"; chat.name = L"Chat App"; chat.wins = {win(L"C:\\x\\app-2\\chat.exe")};
        Entry store; store.key = L"store"; store.name = L"Mail"; store.wins = {win(L"C:\\y\\mail.exe", L"", L"Maker.Mail_abc")};
        Entry web; web.key = L"web"; web.name = L"Some site"; web.wins = {win(L"C:\\z\\chrome.exe", L"Chrome._crx_abc")};
        NItem n; n.id = 1; n.app = L"Chat"; n.aumid = L"com.chat.app"; n.exe = L"C:\\x\\app-1\\chat.exe";
        expect(DotMatches(n, chat) && !DotMatches(n, store) && !DotMatches(n, web), L"dot: a desktop app is found by its program");
        NItem s; s.id = 2; s.app = L"Other name"; s.aumid = L"Maker.Mail_abc!App";
        expect(DotMatches(s, store) && !DotMatches(s, chat), L"dot: a Store app is found by its package");
        NItem c; c.id = 3; c.app = L"Google Chrome"; c.aumid = L"Chrome"; c.exe = L"C:\\z\\chrome.exe";
        expect(!DotMatches(c, web) && !DotMatches(c, chat), L"dot: the browser's notices stay off a web app's button");
        NItem u; u.id = 4; u.app = L"Nothing"; u.aumid = L"some.id"; u.exe = L"C:\\x\\Update.exe";
        expect(!DotMatches(u, chat), L"dot: a shared updater name matches nobody");
        g_items = {n};
        expect(DotFor(chat, false) && !DotFor(store, false), L"dot: shows on the sender only");
        expect(!DotFor(chat, true) && !DotFor(chat, false), L"dot: gone once the app has been in front");
        g_items = {n, n}; g_items[1].id = 5;
        expect(DotFor(chat, false), L"dot: a later notification brings it back");
        ws f = DataPath(L"notif-seen-test.txt"); auto savedKeep = g_saved;
        g_saved.clear(); g_seen = {5, 9}; SaveSeen(f); g_seen.clear(); LoadSeen(f);
        expect(g_seen == std::set<uint32_t>{5, 9}, L"dot: what was seen is kept over a restart"); DeleteFileW(f.c_str()); g_saved = savedKeep;
        g_seen = seenKeep;
    }
    g_items.clear(); g_gone = {7};
    { NItem a, b; a.id = 7; b.id = 8; Take({a, b}); expect(g_items.size() == 1 && g_items[0].id == 8, L"a dismissed one stays gone when an older list arrives"); }
    g_gone.clear(); g_items = keep; g_access = keepAccess;
    {   // the real thing, from this exe: our own test toast is listed, removed by id, and gone (it touches nothing else)
        ws r; std::thread([&r] {
            if (!GetEnvironmentVariableW(L"DB3_TOAST_TEST", nullptr, 0)) { r = L"skipped, not run (DB3_TOAST_TEST=1 runs it)"; return; }   // opt-in: it pops a real notification on the user's screen
            try {
                winrt::init_apartment(winrt::apartment_type::multi_threaded);
                auto l = UserNotificationListener::Current();
                if (l.RequestAccessAsync().get() != UserNotificationListenerAccessStatus::Allowed) { r = L"skip"; return; }
                winrt::Windows::Data::Xml::Dom::XmlDocument x; x.LoadXml(L"<toast><visual><binding template='ToastGeneric'><text>DB3SELFTEST</text></binding></visual></toast>");
                ToastNotificationManager::CreateToastNotifier(L"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe").Show(ToastNotification(x));
                auto find = [&] { uint32_t id = 0; for (auto un : l.GetNotificationsAsync(NotificationKinds::Toast).get()) try { for (auto t : un.Notification().Visual().GetBinding(KnownNotificationBindings::ToastGeneric()).GetTextElements()) if (t.Text() == L"DB3SELFTEST") id = un.Id(); } catch (...) {} return id; };
                uint32_t id = 0; for (int i = 0; i < 20 && !id; i++) { Sleep(150); id = find(); }
                if (!id) { r = L"listed: no"; return; }
                l.RemoveNotification(id); Sleep(400); r = find() ? L"removed: still listed" : L"ok";
            } catch (winrt::hresult_error const& e) { r = Fmt(L"failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); }
        }).join();
        rt = r; expect(r == L"ok" || r.starts_with(L"skip"), (L"listener list+remove from this exe: " + r).c_str());
    }
    detail = bad.empty() ? ws(L"Win+N rule, age text, panel list/fit/names/empty; listener list+remove from this exe: ") + rt : bad; return bad.empty();
}
