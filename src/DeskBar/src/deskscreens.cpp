#include "pch.h"
#include "app.h"
#include "dmstyle.h"
#include <powrprof.h>

// DeskMode: the screen layout (extend / duplicate / one screen), HDR, and "Stay awake at your desk".

// ---------- what is connected ----------
static bool InternalTech(DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY t) {
    return t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL || t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED || t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED;
}
static bool QueryPaths(UINT32 flags, std::vector<DISPLAYCONFIG_PATH_INFO>& paths) {
    UINT32 np = 0, nm = 0; if (GetDisplayConfigBufferSizes(flags, &np, &nm) != ERROR_SUCCESS) return false;
    paths.resize(np); std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm);
    if (QueryDisplayConfig(flags, &np, paths.data(), &nm, modes.data(), nullptr) != ERROR_SUCCESS) return false;
    paths.resize(np); return true;
}
// Plugged-in screens, whether or not Windows is drawing on them: "this screen only" leaves the monitor connected (and the PC still docked).
void ConnectedScreens(int& count, bool& external) {
    count = 0; external = false; std::vector<DISPLAYCONFIG_PATH_INFO> paths; if (!QueryPaths(QDC_ALL_PATHS, paths)) return;
    std::set<std::pair<uint64_t, UINT32>> seen;
    for (auto& p : paths) {
        auto& t = p.targetInfo; if (!t.targetAvailable || !seen.insert({((uint64_t)t.adapterId.HighPart << 32) | t.adapterId.LowPart, t.id}).second) continue;
        count++; if (!InternalTech(t.outputTechnology)) external = true;
    }
}

// ---------- screen layout ----------
// The ids are Windows' own DISPLAYCONFIG_TOPOLOGY_ID: 1 this screen only, 2 duplicate, 4 extend, 8 second screen only. Windows keeps each layout's
// positions and modes, so going back to the id brings the layout back as it was.
int LayoutNow() {
    UINT32 np = 0, nm = 0; if (GetDisplayConfigBufferSizes(QDC_DATABASE_CURRENT, &np, &nm) != ERROR_SUCCESS) return 0;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths(np); std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm); DISPLAYCONFIG_TOPOLOGY_ID id{};
    return QueryDisplayConfig(QDC_DATABASE_CURRENT, &np, paths.data(), &nm, modes.data(), &id) == ERROR_SUCCESS ? (int)id : 0;
}
// The one call that changes screens; the self-test puts a pretend one here.
std::function<bool(int)> g_layoutApply = [](int id) {
    LONG r = SetDisplayConfig(0, nullptr, 0, nullptr, SDC_APPLY | (UINT32)id);   // the SDC_TOPOLOGY_* flags are the topology ids
    Log(L"layout: switch to %d, result %ld", id, r); return r == ERROR_SUCCESS;
};
static ws LayoutFile() { return DataPath(L"layout-before.txt"); }
// The layout to go back to is on disk, with the time it is due, for as long as a switch is unconfirmed. DeskBar's countdown goes back on time; the guard
// process below does it if DeskBar was killed or froze; a shutdown does it at once; failing all that, the next start.
bool LayoutRemember(int prev, uint64_t due) { return WriteAtomic(LayoutFile(), std::to_string(prev) + " " + std::to_string(due)); }
int LayoutPending() { std::string s; return ReadAll(LayoutFile(), s) ? atoi(s.c_str()) : 0; }
void LayoutKeep() { DeleteFileW(LayoutFile().c_str()); }
namespace {
struct LayoutLock {   // one switch at a time, across DeskBar and the guard
    HANDLE m = CreateMutexW(nullptr, FALSE, L"DB3.Layout");
    LayoutLock() { WaitForSingleObject(m, 30000); }
    ~LayoutLock() { ReleaseMutex(m); CloseHandle(m); }
};
}
// Back to the layout before; if Windows refuses it (that screen is gone), to anything that shows a picture. Windows refusing all of them (a locked
// screen) keeps the note, to be tried again.
bool LayoutGoBack() {
    LayoutLock lock; int prev = LayoutPending(); if (!prev) return true;
    for (int id : {prev, (int)SDC_TOPOLOGY_EXTEND, (int)SDC_TOPOLOGY_INTERNAL}) if (g_layoutApply(id)) { LayoutKeep(); return true; }
    return false;
}
// "--layoutguard": waits beside DeskBar while a switch is unconfirmed, and goes back if the time passes and nobody else has.
int RunLayoutGuard() {
    for (DWORD wait = 250;; Sleep(wait)) {
        std::string s; if (!ReadAll(LayoutFile(), s)) { if (!FileExists(LayoutFile())) return 0; continue; }   // kept, or gone back already
        int prev = 0; unsigned long long due = 0; if (sscanf_s(s.c_str(), "%d %llu", &prev, &due) < 1 || !prev) return 0;
        if (Now() < due + 2000) { wait = 250; continue; }   // 2 s after DeskBar's own countdown, which goes first when it can
        Log(L"layout: not confirmed and DeskBar has not gone back, the guard does"); if (LayoutGoBack()) { Sleep(300); return 0; }   // the log is written on a thread of its own: give it a moment
        wait = std::min<DWORD>(wait * 2, 60000);
    }
}
static bool LayoutGuardStart() {
    wchar_t exe[MAX_PATH]; GetModuleFileNameW(nullptr, exe, MAX_PATH); ws cmd = L"\"" + ws(exe) + L"\" --layoutguard";
    STARTUPINFOW si{sizeof si}; si.dwFlags = STARTF_FORCEOFFFEEDBACK; PROCESS_INFORMATION pi{};   // no busy pointer for a process with no window
    if (!CreateProcessW(exe, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) { Log(L"layout: can't start the guard (%lu)", GetLastError()); return false; }
    CloseHandle(pi.hThread); CloseHandle(pi.hProcess); return true;
}

namespace {
struct KeepWnd : Wnd {
    KeepWnd() { noActivate = false; }
    LRESULT Proc(UINT m, WPARAM w, LPARAM l) override;
    Label* left = nullptr; uint64_t until = 0; UINT_PTR tick = 0;
    void Place() {   // the middle of the main screen of the new layout (looked at again each tick: Windows is still moving things right after a switch)
        MONITORINFO mi{sizeof mi}; if (!GetMonitorInfoW(MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY), &mi)) return;
        Sz d = root->Measure({380, INF}); int w = (int)ceilf(380 * scale), h = (int)ceilf(d.h * scale);
        SetWindowPos(hwnd, HWND_TOPMOST, (mi.rcWork.left + mi.rcWork.right - w) / 2, (mi.rcWork.top + mi.rcWork.bottom - h) / 2, w, h, SWP_NOACTIVATE);
    }
};
std::unique_ptr<KeepWnd> g_keep;
bool g_switching = false;

void KeepClose() {
    if (!g_keep) return;
    if (g_keep->tick) { UiKillTimer(g_keep->tick); g_keep->tick = 0; }
    g_keep->CancelInput(); if (g_keep->hwnd) ShowWindow(g_keep->hwnd, SW_HIDE);
}
void Revert() {
    KeepClose(); if (g_switching) return; g_switching = true;
    std::thread([] { LayoutGoBack(); UiPost([] { g_switching = false; }); }).detach();
}
void KeepShow() {
    if (!LayoutPending()) return;   // gone back meanwhile: nothing to ask
    if (!g_keep) {
        g_keep = std::make_unique<KeepWnd>();
        if (!g_keep->Create(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, WS_POPUP, 0, 0, 10, 10)) { g_keep.reset(); Revert(); return; }   // no way to ask: don't leave the new layout
        StyleFlyout(g_keep->hwnd, true);
        g_keep->onKeyDown = [](UINT vk, bool, bool) { if (vk != VK_ESCAPE) return false; UiPost([] { Revert(); }); return true; };
    }
    KeepWnd& k = *g_keep; KeepClose(); SetWindowPos(k.hwnd, nullptr, 0, 0, 10, 10, SWP_NOACTIVATE | SWP_NOZORDER); k.UpdateScale();   // on the main screen first, for its scaling
    {
        dm::Scope s; View* r = k.root; r->Clear(); k.left = nullptr;
        r->lay = Lay::V; r->bg = SolidC(dm::Raw(0x202226)); r->radius = 8; r->borderW = 1; r->border = dm::Raw(0xFFFFFF, 0x30); r->pad = Thick(20, 18);
        MkLabel(r, L"Keep this layout?", FText(18, 600));
        k.left = MkLabel(r, L"Going back in 15 s", FText(13), Col(K::White, 0xB0)); k.left->margin = Thick(0, 6, 0, 16);
        auto* row = MkBox(r, Lay::Uniform); row->cols = 2; row->gap = 10;
        auto button = [&](const ws& text, bool primary, std::function<void()> fn) {
            auto* b = MkBox(row); b->hit = true; b->radius = 10; b->pad = Thick(12, 9); b->bg = primary ? dm::Glow() : dm::Fill(0x14); b->bgHover = primary ? dm::Glow() : dm::Fill(0x24); b->onClick = std::move(fn);
            auto* l = MkLabel(b, text, FText(14, 600)); l->ha = l->va = Al::Center;
        };
        button(L"Go back", false, [] { UiPost([] { Revert(); }); });
        button(L"Keep", true, [] { UiPost([] { LayoutKeep(); KeepClose(); }); });
    }
    k.until = Now() + 15000; LayoutRemember(LayoutPending(), k.until); k.Place(); k.Show(SW_SHOW); ForceForeground(k.hwnd); k.Relayout();
    k.tick = UiTimer(250, [] {
        if (!g_keep || !g_keep->left) return; uint64_t now = Now();
        if (now >= g_keep->until) { Revert(); return; }
        g_keep->left->Set(Fmt(L"Going back in %d s", (int)((g_keep->until - now + 999) / 1000))); g_keep->Place();
    });
}

LRESULT KeepWnd::Proc(UINT m, WPARAM w, LPARAM l) {
    if (m == WM_CLOSE) { UiPost([] { Revert(); }); return 0; }   // Alt+F4 is "Go back"; closing the window for real would lose the prompt for good
    return Wnd::Proc(m, w, l);
}
}

void LayoutSwitch(int id, std::function<void()> done) {   // UI thread
    if (g_switching) return;
    int now = LayoutNow(); if (!now || now == id) return;
    int pending = LayoutPending();   // an unconfirmed switch keeps the first way back
    if (!LayoutRemember(pending ? pending : now, Now() + 15000) || !LayoutGuardStart()) { Log(L"layout: no sure way back, not switching"); if (!pending) LayoutKeep(); return; }
    KeepClose(); g_switching = true;
    std::thread([id, done] {
        bool ok; { LayoutLock lock; ok = g_layoutApply(id); }
        UiPost([id, ok, done] {
            g_switching = false;
            if (LayoutPending() == (ok ? id : LayoutNow())) LayoutKeep(); else KeepShow();   // already on the way-back layout (picked again, or refused with nothing earlier pending): nothing to ask
            if (done) done();
        });
    }).detach();
}
void LayoutRecover() {   // at start: a switch nobody confirmed (DeskBar stopped during the countdown)
    int prev = LayoutPending(); if (!prev) return;
    Log(L"layout: a switch was not confirmed before DeskBar stopped, going back");
    LayoutRemember(prev, 0);   // due now (the old time means nothing after a reboot); the guard retries if Windows refuses
    if (!LayoutGuardStart()) std::thread([] { LayoutGoBack(); }).detach();
}

// ---------- HDR ----------
// Windows 11 24H2 has its own HDR calls; the older "advanced color" ones also count wide colour as on (some screens run wide colour with HDR off).
std::vector<HdrScreen> HdrScreens() {
    std::vector<HdrScreen> out; std::vector<DISPLAYCONFIG_PATH_INFO> paths; if (!QueryPaths(QDC_ONLY_ACTIVE_PATHS, paths)) return out;
    for (auto& p : paths) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src{}; src.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof src, p.sourceInfo.adapterId, p.sourceInfo.id};
        if (DisplayConfigGetDeviceInfo(&src.header) != ERROR_SUCCESS) continue;
        HdrScreen h{src.viewGdiDeviceName, p.targetInfo.adapterId, p.targetInfo.id};
        DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 i2{}; i2.header = {DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2, sizeof i2, h.adapter, h.target};
        if (DisplayConfigGetDeviceInfo(&i2.header) == ERROR_SUCCESS) { if (!i2.highDynamicRangeSupported) continue; h.on = i2.highDynamicRangeUserEnabled; h.newApi = true; }
        else {
            DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO i1{}; i1.header = {DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO, sizeof i1, h.adapter, h.target};
            if (DisplayConfigGetDeviceInfo(&i1.header) != ERROR_SUCCESS || !i1.advancedColorSupported || i1.advancedColorForceDisabled) continue;
            h.on = i1.advancedColorEnabled;
        }
        out.push_back(h);
    }
    return out;
}
void HdrSet(const HdrScreen& h, bool on) {
    LONG r;
    if (h.newApi) { DISPLAYCONFIG_SET_HDR_STATE s{}; s.header = {DISPLAYCONFIG_DEVICE_INFO_SET_HDR_STATE, sizeof s, h.adapter, h.target}; s.enableHdr = on; r = DisplayConfigSetDeviceInfo(&s.header); }
    else { DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE s{}; s.header = {DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE, sizeof s, h.adapter, h.target}; s.enableAdvancedColor = on; r = DisplayConfigSetDeviceInfo(&s.header); }
    Log(L"hdr: %s %s, result %ld", h.device.c_str(), on ? L"on" : L"off", r);
}

// ---------- stay awake at your desk ----------
// While docked and on the charger: no sleep or screen-off by itself, and the lid does nothing. Only the CHARGER's lid action is changed, so on battery
// Windows' own battery setting applies even if DeskBar is gone. What it was is kept in a file until it is put back.
static const GUID kButtons = {0x4f971e89, 0xeebd, 0x4455, {0xa8, 0xde, 0x9e, 0x59, 0x04, 0x0e, 0x73, 0x47}};
static const GUID kLid = {0x5ca83367, 0x6e45, 0x459f, {0xa2, 0x7b, 0x47, 0x6b, 0x1d, 0x01, 0xc9, 0x36}};
static LidIo RealLid() {
    return {[](GUID& s) { GUID* p = nullptr; if (PowerGetActiveScheme(nullptr, &p) != ERROR_SUCCESS) return false; s = *p; LocalFree(p); return true; },
            [](const GUID& s, DWORD& v) { return PowerReadACValueIndex(nullptr, &s, &kButtons, &kLid, &v) == ERROR_SUCCESS; },
            [](const GUID& s, DWORD v) {
                DWORD r = PowerWriteACValueIndex(nullptr, &s, &kButtons, &kLid, v);
                DWORD a = 0; GUID* p = nullptr; if (r == ERROR_SUCCESS && PowerGetActiveScheme(nullptr, &p) == ERROR_SUCCESS) { if (IsEqualGUID(*p, s)) a = PowerSetActiveScheme(nullptr, &s); LocalFree(p); }   // takes effect now
                static std::pair<DWORD, DWORD> said{~0ul, ~0ul}; if (said != std::pair{v, r}) { said = {v, r}; Log(L"stay awake: lid action on the charger set to %lu, write %lu, apply %lu", v, r, a); }   // once, not every 2 s while refused
                return r == ERROR_SUCCESS;   // written = it must be given back, whether or not the re-apply worked
            }};
}
void AwakeLid(bool want, const LidIo& io, const ws& file, bool keep) {
    if (!want && keep) return;   // the monitor is there but no charger: the battery value rules, so no rewrite (and no re-apply of the plan) at every plug and unplug
    std::string text; bool saved = ReadAll(file, text); if (!want && !saved) return;
    GUID now{}; if (!io.scheme(now)) return;
    if (saved) {
        GUID was{}; unsigned long original = 1; char narrow[64] = "";
        if (sscanf_s(text.c_str(), "%63s %lu", narrow, (unsigned)sizeof narrow, &original) != 2 || FAILED(CLSIDFromString(Widen(narrow).c_str(), &was))) { DeleteFileW(file.c_str()); saved = false; }
        else if (!want || !IsEqualGUID(was, now)) {   // over, or the power plan was changed: give the old plan its lid action back
            DWORD v = 0; bool read = io.get(was, v); if (!read && IsEqualGUID(was, now)) return;   // another plan that cannot be read is gone: nothing to give back
            if (read && v == 0 && !io.set(was, original)) return;   // kept in the file, tried again
            DeleteFileW(file.c_str()); saved = false;       // changed by hand since (not 0): theirs stays
        }
    }
    if (want && !saved) {
        DWORD v = 0; if (!io.get(now, v) || v == 0) return;   // already "do nothing": nothing to change or give back
        wchar_t g[64]; StringFromGUID2(now, g, 64);
        if (!WriteAtomic(file, Narrow(g) + " " + std::to_string(v))) return;   // first the way back
        if (!io.set(now, 0)) DeleteFileW(file.c_str());
    }
}
static bool g_awake = false, g_ending = false;
static void Awake(bool want, bool keep = false) {   // UI thread: the request belongs to the thread that made it, and ends with the process
    if (want != g_awake) { g_awake = want; SetThreadExecutionState(want ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED : ES_CONTINUOUS); Log(L"stay awake: %s", want ? L"on (docked, on the charger)" : L"off"); }
    static const LidIo io = RealLid(); AwakeLid(want, io, DataPath(L"awake-lid.txt"), keep);
}
void StayAwakeUpdate() {
    if (g_dev || g_ending) return;   // a dev copy never touches the real power settings
    static uint64_t seen = 0; bool monitor = false;
    if (S.dmStayAwake) { int n; ConnectedScreens(n, monitor); }
    if (monitor) seen = Now();
    bool keep = S.dmStayAwake && seen && Now() - seen < 10000;   // a dock that drops out for a moment must not cost two re-applies of the plan
    SYSTEM_POWER_STATUS ps{}; bool ac = GetSystemPowerStatus(&ps) && ps.ACLineStatus == 1;   // unknown power counts as battery
    Awake(monitor && ac, keep);
}
void StayAwakeStop() { Awake(false); }   // quit, uninstall, giving up
void StayAwakeEnd() { g_ending = true; Awake(false); }   // shut down or sign out: the next tick must not take it again
