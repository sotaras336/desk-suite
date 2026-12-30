#include "pch.h"
#include "app.h"
#include "bar.h"
#include "flyout.h"
#include "quick.h"
#include "gameevening.h"
#include <sstream>

// DeskMode's core, inside DeskBar (one process less): every screen's refresh rate, the power mode, and the two presets. The same calls DeskMode used and proved
// safe on this PC (ChangeDisplaySettingsEx, queued with CDS_NORESET and applied in one commit, then checked and retried; the built-in screen switches seamlessly via
// SetDisplayConfig's virtual refresh rate); nothing here touches the GPU driver directly.

namespace {
bool IsInternalTarget(const ws& gdiName) {   // the built-in panel: Windows' own display topology says which output is internal
    UINT32 np = 0, nm = 0; if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &np, &nm) != ERROR_SUCCESS) return false;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths(np); std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm);
    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &np, paths.data(), &nm, modes.data(), nullptr) != ERROR_SUCCESS) return false;
    for (UINT32 i = 0; i < np; i++) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src{}; src.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME; src.header.size = sizeof src; src.header.adapterId = paths[i].sourceInfo.adapterId; src.header.id = paths[i].sourceInfo.id;
        if (DisplayConfigGetDeviceInfo(&src.header) != ERROR_SUCCESS || !EqI(src.viewGdiDeviceName, gdiName)) continue;
        auto t = paths[i].targetInfo.outputTechnology;
        return t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL || t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED || t == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED;
    }
    return false;
}
ws FriendlyName(const ws& gdiName, const ws& fallback) {   // the monitor's own name from its EDID ("LG ULTRAGEAR"), not "Generic PnP Monitor"
    UINT32 np = 0, nm = 0; if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &np, &nm) != ERROR_SUCCESS) return fallback;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths(np); std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm);
    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &np, paths.data(), &nm, modes.data(), nullptr) != ERROR_SUCCESS) return fallback;
    for (UINT32 i = 0; i < np; i++) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src{}; src.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME; src.header.size = sizeof src; src.header.adapterId = paths[i].sourceInfo.adapterId; src.header.id = paths[i].sourceInfo.id;
        if (DisplayConfigGetDeviceInfo(&src.header) != ERROR_SUCCESS || !EqI(src.viewGdiDeviceName, gdiName)) continue;
        DISPLAYCONFIG_TARGET_DEVICE_NAME tn{}; tn.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME; tn.header.size = sizeof tn; tn.header.adapterId = paths[i].targetInfo.adapterId; tn.header.id = paths[i].targetInfo.id;
        if (DisplayConfigGetDeviceInfo(&tn.header) == ERROR_SUCCESS && tn.monitorFriendlyDeviceName[0]) return tn.monitorFriendlyDeviceName;
    }
    return fallback;
}
const GUID kModes[4] = {{0, 0, 0, {0}}, {0x3af9b8d9, 0x7c97, 0x431d, {0xad, 0x78, 0x34, 0xa8, 0xbf, 0xea, 0x43, 0x9f}}, {0xded574b5, 0x45a0, 0x4f42, {0x87, 0x37, 0x46, 0x34, 0x5c, 0x09, 0xc2, 0x38}},
    {0x961cc777, 0x2547, 0x4f9d, {0x81, 0x74, 0x7d, 0x86, 0x18, 0x1b, 0x8a, 0x7a}}};
using PowerGetFn = DWORD(WINAPI*)(GUID*); using PowerSetFn = DWORD(WINAPI*)(const GUID*);
bool OnAc() { SYSTEM_POWER_STATUS s{}; return !GetSystemPowerStatus(&s) || s.ACLineStatus != 0; }
}

std::vector<ScreenMode> ScreenModes() {
    std::vector<ScreenMode> out;
    for (DWORD i = 0;; i++) {
        DISPLAY_DEVICEW ad{sizeof ad}; if (!EnumDisplayDevicesW(nullptr, i, &ad, 0)) break;
        if (!(ad.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP)) continue;
        DEVMODEW cur{}; cur.dmSize = sizeof cur; if (!EnumDisplaySettingsW(ad.DeviceName, ENUM_CURRENT_SETTINGS, &cur)) continue;
        DISPLAY_DEVICEW mon{sizeof mon}; EnumDisplayDevicesW(ad.DeviceName, 0, &mon, 0);
        ScreenMode s; s.device = ad.DeviceName; s.hz = (int)cur.dmDisplayFrequency; s.internal = IsInternalTarget(ad.DeviceName);
        s.name = s.internal ? L"Built-in screen" : FriendlyName(ad.DeviceName, mon.DeviceString[0] ? ws(mon.DeviceString) : ws(L"Monitor"));
        std::set<int> rates;
        for (DWORD m = 0;; m++) { DEVMODEW dm{}; dm.dmSize = sizeof dm; if (!EnumDisplaySettingsW(ad.DeviceName, m, &dm)) break; if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight && dm.dmDisplayFrequency > 1) rates.insert((int)dm.dmDisplayFrequency); }
        s.rates.assign(rates.begin(), rates.end()); out.push_back(s);
    }
    std::stable_sort(out.begin(), out.end(), [](const ScreenMode& a, const ScreenMode& b) { return a.internal && !b.internal; });
    return out;
}

// The built-in screen: keep the panel's signal at its highest rate and change only the rate Windows draws at (Windows 11's "virtual refresh rate"), so a switch
// never resets the screen. Measured on this PC 2026-11-26: a real mode change stops the screen ~1.3 s (the black flash), a virtual one under 42 ms.
// Only the first switch after the panel left its top mode is a real one (one flash). False = not possible here: the caller uses the old way.
// shortcut: built-in screens only (the LG is untested with it), try it on monitors once tested there.
static bool SetVirtualRate(const ws& dev, int hz, bool quiet = false) {   // quiet: seamless or nothing
    int top = 0; DEVMODEW cur{}; cur.dmSize = sizeof cur; if (!EnumDisplaySettingsW(dev.c_str(), ENUM_CURRENT_SETTINGS, &cur)) return false;
    for (DWORD m = 0;; m++) { DEVMODEW dm{}; dm.dmSize = sizeof dm; if (!EnumDisplaySettingsW(dev.c_str(), m, &dm)) break; if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight) top = std::max(top, (int)dm.dmDisplayFrequency); }
    if (hz > top) return false;
    const UINT32 qf = QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE | QDC_VIRTUAL_REFRESH_RATE_AWARE;
    for (int pass = 0; pass < 2; pass++) {
        UINT32 np = 0, nm = 0; if (GetDisplayConfigBufferSizes(qf, &np, &nm) != ERROR_SUCCESS) return false;
        std::vector<DISPLAYCONFIG_PATH_INFO> paths(np); std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm);
        if (QueryDisplayConfig(qf, &np, paths.data(), &nm, modes.data(), nullptr) != ERROR_SUCCESS) return false;
        for (UINT32 i = 0; i < np; i++) {
            DISPLAYCONFIG_SOURCE_DEVICE_NAME src{}; src.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME; src.header.size = sizeof src; src.header.adapterId = paths[i].sourceInfo.adapterId; src.header.id = paths[i].sourceInfo.id;
            if (DisplayConfigGetDeviceInfo(&src.header) != ERROR_SUCCESS || !EqI(src.viewGdiDeviceName, dev)) continue;
            auto& t = paths[i].targetInfo; UINT32 ti = t.targetModeInfoIdx;
            if (!(paths[i].flags & DISPLAYCONFIG_PATH_SUPPORT_VIRTUAL_MODE) || ti >= nm || modes[ti].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_TARGET) return false;
            auto vs = modes[ti].targetMode.targetVideoSignalInfo.vSyncFreq; int panel = vs.Denominator ? (int)((vs.Numerator + vs.Denominator / 2) / vs.Denominator) : 0;
            if (panel < top) {   // the panel's signal is below its top rate: one real switch up to it, then the rest is seamless
                if (pass || quiet) return false;
                DEVMODEW dm = cur; dm.dmDisplayFrequency = top; dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
                LONG r = ChangeDisplaySettingsExW(dev.c_str(), &dm, nullptr, CDS_UPDATEREGISTRY, nullptr); Log(L"display: panel signal %d -> %d Hz (one real switch), result %ld", panel, top, r);
                if (r != DISP_CHANGE_SUCCESSFUL) return false;
                break;
            }
            t.refreshRate = {(UINT32)hz, 1};
            LONG r = SetDisplayConfig(np, paths.data(), nm, modes.data(), SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_SAVE_TO_DATABASE | SDC_VIRTUAL_MODE_AWARE | SDC_VIRTUAL_REFRESH_RATE_AWARE);
            Log(L"display: %s drawn at %d Hz, panel signal stays %d Hz (seamless), result %ld", dev.c_str(), hz, panel, r);
            return r == ERROR_SUCCESS;
        }
        if (!pass && np) continue;
        return false;
    }
    return false;
}

// All the changes queued and applied in one commit (one blink), then checked: Windows reshuffles the screens while the power mode changes and can drop a request,
// so it looks again and retries a few times (DeskMode's "Go easy stayed at 120 Hz" fix).
static std::recursive_mutex g_dmMu;   // Go max, Go easy, the dock switch and a hand-picked rate each run on their own thread: one at a time, in the order asked, or their retry loops fight
bool SetScreenRates(const std::vector<std::pair<ws, int>>& want, bool (*blocked)()) {
    std::lock_guard<std::recursive_mutex> lk(g_dmMu);
    for (int attempt = 0; attempt < 4; attempt++) {
        if (blocked && blocked()) { Log(L"display: a game is full screen: screen rates left alone"); return false; }
        int queued = 0, refused = 0;   // refused: Windows said no to a change (it used to count as "nothing to do" and was reported as done)
        for (auto& [dev, hz] : want) {
            DEVMODEW dm{}; dm.dmSize = sizeof dm; if (!EnumDisplaySettingsW(dev.c_str(), ENUM_CURRENT_SETTINGS, &dm) || (int)dm.dmDisplayFrequency == hz) continue;
            if (IsInternalTarget(dev) && SetVirtualRate(dev, hz)) continue;
            dm.dmDisplayFrequency = hz; dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
            LONG q = ChangeDisplaySettingsExW(dev.c_str(), &dm, nullptr, CDS_UPDATEREGISTRY | CDS_NORESET, nullptr);
            if (q == DISP_CHANGE_SUCCESSFUL) queued++; else { refused++; Log(L"display: Windows refused %d Hz on %s, result %ld (try %d)", hz, dev.c_str(), q, attempt + 1); }
        }
        if (!queued && !refused) return true;   // everything is where it should be
        if (!queued) { Sleep(600); continue; }   // every change refused: look again, Windows may be reshuffling the screens
        LONG r = ChangeDisplaySettingsExW(nullptr, nullptr, nullptr, 0, nullptr); Log(L"display: %d rate change(s) committed, result %ld (try %d)", queued, r, attempt + 1);
        Sleep(600);
    }
    for (auto& [dev, hz] : want) { DEVMODEW dm{}; dm.dmSize = sizeof dm; if (EnumDisplaySettingsW(dev.c_str(), ENUM_CURRENT_SETTINGS, &dm) && (int)dm.dmDisplayFrequency != hz) { Log(L"display: %s stayed at %d Hz, wanted %d: giving up", dev.c_str(), (int)dm.dmDisplayFrequency, hz); return false; } }
    return true;
}

int PowerModeFor(bool ac) {   // 0 recommended, 1 better, 2 best performance, 3 best power efficiency; -1 unknown
    auto fn = (PowerGetFn)GetProcAddress(LoadLibraryW(L"powrprof.dll"), ac ? "PowerGetUserConfiguredACPowerMode" : "PowerGetUserConfiguredDCPowerMode");
    GUID g{}; if (!fn || fn(&g) != 0) return -1;
    for (int i = 0; i < 4; i++) if (IsEqualGUID(g, kModes[i])) return i;
    return -1;
}
int PowerModeNow() { return PowerModeFor(OnAc()); }
// Windows keeps one mode for the charger and one for the battery: `ac` says which is written, whatever the power is right now.
void SetPowerModeFor(bool ac, int mode) {
    if (mode < 0 || mode > 3) return;
    auto fn = (PowerSetFn)GetProcAddress(LoadLibraryW(L"powrprof.dll"), ac ? "PowerSetUserConfiguredACPowerMode" : "PowerSetUserConfiguredDCPowerMode");
    if (fn) fn(&kModes[mode]);
}
void SetPowerModeNow(int mode) { SetPowerModeFor(OnAc(), mode); }

// Go max: every screen at its highest rate, Best performance, Energy saver off. Go easy: 60 Hz (or the nearest below), Recommended, Energy saver on.
// The rate a preset wants for a screen: 0 = its highest; otherwise that rate, or the nearest one below it (or its lowest).
int PickRate(const ScreenMode& s, int want) { if (s.rates.empty()) return s.hz; if (want <= 0) return s.rates.back(); int hz = s.rates.front(); for (int r : s.rates) if (r <= want) hz = r; return hz; }
// The power half of a preset: the power mode, then Energy saver (want: 1 on, 0 off, -1 leave it). Logged step by step: seen: Energy saver flip instead of being set (2026-12-13).
void DeskModePower(int mode, int want, const wchar_t* who, bool battery) {   // battery: write the battery's mode, even if the charger is back by now
    int before = EnergySaverIsOn(); if (battery) SetPowerModeFor(false, mode); else SetPowerModeNow(mode); int mid = EnergySaverIsOn();
    bool ok = want >= 0 && mid >= 0 && EnergySaverSet(want == 1);
    Log(L"deskmode: %s: Energy saver %d before, %d after the power mode, wants %d, set %d, now %d", who, before, mid, want, ok, EnergySaverIsOn());
}
// Go max / Go easy, as chosen in DeskMode's settings: the rates, the power mode, Energy saver.
void DeskModeGo(bool max) {
    std::lock_guard<std::recursive_mutex> lk(g_dmMu);
    std::vector<std::pair<ws, int>> want;
    for (auto& s : ScreenModes()) { if (s.rates.empty()) continue; want.push_back({s.device, PickRate(s, max ? (s.internal ? S.dmMaxLaptopHz : S.dmMaxMonitorHz) : (s.internal ? S.dmEasyHz : S.dmEasyMonitorHz))}); }
    DeskModePower(max ? S.dmMaxMode : S.dmEasyMode, max ? (S.dmMaxSaverOff ? 0 : -1) : (S.dmEasySaverOn ? 1 : -1), max ? L"Go max" : L"Go easy");   // first: Windows reshuffles the screens when the power mode changes
    SetScreenRates(want); Log(L"deskmode: %s", max ? L"Go max" : L"Go easy");
}

// The old DeskMode app still running would fight over the same screens: while it runs, DeskBar's copy only shows and acts when asked, never by itself.
bool DeskModeAppRunning() {
    HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return false; PROCESSENTRY32W pe{sizeof pe}; bool found = false;
    for (BOOL ok = Process32FirstW(s, &pe); ok && !found; ok = Process32NextW(s, &pe)) found = EqI(pe.szExeFile, L"DeskMode.exe");
    CloseHandle(s); return found;
}

// By itself (DeskMode's main job): a monitor and the charger connected -> Go max; one of them gone -> back to how the screens and power mode were before.
// "How it was" is kept in a file too: DeskBar restarting while docked used to take the Go max state as the one to go back to.
std::string DockSnapText(const DockSnap& s) {
    std::string out = std::to_string(s.mode) + " " + std::to_string(s.saver) + "\n";
    for (auto& [dev, hz] : s.rates) out += std::to_string(hz) + " " + Narrow(dev) + "\n";
    return out;
}
bool DockSnapParse(const std::string& text, DockSnap& s) {
    std::istringstream in(text); s = {}; if (!(in >> s.mode >> s.saver)) return false;
    int hz; std::string dev; while (in >> hz >> dev) s.rates.push_back({Widen(dev), hz});
    return !s.rates.empty();
}
// A full-screen game, not a full-screen video: full-screen YouTube or VLC is not a reason to leave the screens alone.
bool GameFullscreenUp(ws* out) {
    for (auto& m : Monitors()) {
        ws who; if (!IsFullscreenOn(m.bounds, &who)) continue;
        bool video = false; for (const wchar_t* b : {L"chrome.exe", L"msedge.exe", L"firefox.exe", L"brave.exe", L"opera.exe", L"vivaldi.exe", L"arc.exe", L"vlc.exe", L"mpc-hc.exe", L"mpc-hc64.exe", L"mpc-be64.exe", L"potplayermini64.exe", L"mpv.exe", L"wmplayer.exe", L"microsoft.media.player.exe"}) if (who.size() >= wcslen(b) && who.compare(who.size() - wcslen(b), wcslen(b), b) == 0) video = true;
        if (!video) { if (out) *out = who; return true; }
    }
    return false;
}
namespace { bool g_docked = false, g_haveSnap = false, g_loaded = false; DockSnap g_snap; uint64_t g_lastCheck = 0; int g_steady = 0; }

// "Go easy when the charger is unplugged" (with or without a monitor). The file unplug-before.txt is the state: while it is there, the unplug's Go easy
// is on, and it holds what was there before and what was set, so plugging in (even after a DeskBar restart) puts back only what nobody changed by hand.
// Nothing here may blink: the built-in screen switches the seamless way or not at all, external screens keep their rate.
std::string EasyText(const DockSnap& before, const DockSnap& set) { return DockSnapText(before) + "set\n" + DockSnapText(set); }
bool EasyParse(const std::string& text, DockSnap& before, DockSnap& set) {
    size_t at = text.find("set\n"); if (at == std::string::npos) return false;
    DockSnapParse(text.substr(0, at), before); DockSnapParse(text.substr(at + 4), set); return true;
}
// What to do about a report of the power source (was: -1 = the first one since DeskBar started): 1 go easy, -1 put back, 0 nothing.
// Starting up never puts Go easy on; on the charger it still finishes a plug-in that happened while DeskBar was not looking.
int EasyWant(int was, bool ac, bool on) { return was == (int)ac ? 0 : ac ? -1 : was == 1 && on ? 1 : 0; }
// Only what is still as the unplug left it goes back (-1 / no rate = leave it alone).
DockSnap EasyUndo(const DockSnap& before, const DockSnap& set, const DockSnap& now) {
    auto back = [](int b, int s, int n) { return b != s && n == s ? b : -1; };
    DockSnap u{{}, back(before.mode, set.mode, now.mode), back(before.saver, set.saver, now.saver)};
    for (auto& [dev, b] : before.rates) for (auto& [d2, s] : set.rates) for (auto& [d3, n] : now.rates) if (d2 == dev && d3 == dev && back(b, s, n) > 0) u.rates.push_back({dev, b});
    return u;
}
// The dock switch's way back, on battery with Go easy on: the built-in screen and Energy saver stay easy, and what they were before docking becomes
// what plugging in puts back. The rest of the dock's way back happens as ever.
void EasyKeep(DockSnap& before, const DockSnap& set, DockSnap& dock) {
    for (auto& [dev, s] : set.rates) for (size_t i = 0; i < dock.rates.size(); i++) if (dock.rates[i].first == dev) {
        for (auto& b : before.rates) if (b.first == dev) b.second = dock.rates[i].second;
        dock.rates.erase(dock.rates.begin() + i); break;
    }
    if (dock.saver >= 0) before.saver = dock.saver;
    dock.saver = -1;
}
static ws EasyFile() { return DataPath(L"unplug-before.txt"); }
static bool EasyLoad(DockSnap& before, DockSnap& set) { std::string text; return ReadAll(EasyFile(), text) && EasyParse(text, before, set); }
static DockSnap EasyNow() {   // the built-in screens, the battery's power mode, Energy saver
    DockSnap s{{}, PowerModeFor(false), EnergySaverIsOn()};
    for (auto& m : ScreenModes()) if (m.internal) s.rates.push_back({m.device, m.hz});
    return s;
}
static void SetQuietRates(const std::vector<std::pair<ws, int>>& want) {
    for (auto& [dev, hz] : want) for (int attempt = 0;; attempt++) {
        DEVMODEW dm{}; dm.dmSize = sizeof dm; if (!EnumDisplaySettingsW(dev.c_str(), ENUM_CURRENT_SETTINGS, &dm) || (int)dm.dmDisplayFrequency == hz) break;
        if (attempt == 4) { Log(L"display: %s stays at %d Hz: the switch to %d would blink or was refused", dev.c_str(), (int)dm.dmDisplayFrequency, hz); break; }
        SetVirtualRate(dev, hz, true); Sleep(400);   // looked at again: Windows reshuffles the screens while the power mode changes
    }
}
static std::atomic<int> g_powerGen{0};
static void EasyRun(bool easy, int gen, uint64_t at) {
    std::lock_guard<std::recursive_mutex> lk(g_dmMu);
    if (gen != g_powerGen) return;   // the charger came or went again since
    DockSnap before, set; bool on = EasyLoad(before, set);
    if (easy == on) return;
    if (easy) {
        before = EasyNow(); set = {{}, S.dmEasyMode, S.dmEasySaverOn ? 1 : before.saver};
        for (auto& s : ScreenModes()) if (s.internal && !s.rates.empty()) set.rates.push_back({s.device, PickRate(s, S.dmEasyHz)});
        WriteAtomic(EasyFile(), EasyText(before, set));   // first: a DeskBar stopped half way still knows the way back
        DeskModePower(S.dmEasyMode, S.dmEasySaverOn ? 1 : -1, L"unplugged", true);
        SetQuietRates(set.rates);
        WriteAtomic(EasyFile(), EasyText(before, EasyNow()));   // what really got set, to tell it from a change by hand
    } else {
        DockSnap u = EasyUndo(before, set, EasyNow());
        SetPowerModeFor(false, u.mode); if (u.saver >= 0) EnergySaverSet(u.saver == 1); SetQuietRates(u.rates);
        DeleteFileW(EasyFile().c_str());
    }
    Log(L"deskmode: %s, %llu ms after the power change", easy ? L"unplugged: Go easy is on" : L"plugged in: put back what was not changed by hand", (unsigned long long)(Now() - at));
}
static int g_easyWant = 0; static uint64_t g_powerAt = 0;   // UI thread: waiting to be done (a full-screen game is up)
static void EasyStep() {
    if (g_easyWant > 0 && !S.dmEasyUnplug) g_easyWant = 0;   // switched off while it waited
    // never during a game, whatever "Hands off during games" says; nor while a game preset holds these settings (closing it would put Go easy back, on the charger too)
    if (!g_easyWant || DeskModeAppRunning() || GameFullscreenUp() || PresetHoldsPower(DataDir())) return;
    std::thread(EasyRun, g_easyWant > 0, g_powerGen.load(), g_powerAt).detach(); g_easyWant = 0;
}
void DeskModeOnPower(bool ac) {   // UI thread
    static int last = -1; int was = last; last = ac;
    if (was == (int)ac) return;
    if (was >= 0) StayAwakeUpdate();   // off the charger: let it sleep at once
    ++g_powerGen; g_powerAt = Now(); g_easyWant = EasyWant(was, ac, S.dmEasyUnplug);
    Log(L"power: %s%s", ac ? L"on the charger" : L"on battery", was < 0 ? L" (at start)" : L"");
    EasyStep();
}
void DeskModeTick() {
    uint64_t now = Now(); if (now - g_lastCheck < 2000) return; g_lastCheck = now;
    AutoPresetsTick();
    EasyStep();
    StayAwakeUpdate();
    if (!S.dmAutoMax && !S.dmRestore && !S.soundFollow) return;
    auto scr = ScreenModes(); bool ext = std::any_of(scr.begin(), scr.end(), [](const ScreenMode& m) { return !m.internal; });
    if (!ext && OnAc()) { int n; ConnectedScreens(n, ext); }   // "this screen only" or "duplicate" with the monitor still plugged in is not an undock
    bool docked = ext && OnAc();
    if (S.soundFollow) SoundDeskTick(docked, S.dmGameLock && GameFullscreenUp());   // sounddesk.cpp; it keeps its own count of how long this has held
    if (!S.dmAutoMax && !S.dmRestore) return;
    if (!g_loaded) {   // a saved "how it was" means the dock switch already happened: docked now, a hand-picked Go easy or rate stays; undocked, it is still to be undone
        g_loaded = true; std::string text; g_haveSnap = ReadAll(DataPath(L"dock-before.txt"), text) && DockSnapParse(text, g_snap); g_docked = g_haveSnap;
    }
    if (docked == g_docked) { g_steady = 0; return; }
    // Only once the new state has held for ~10 s: a game switching screen modes makes the LG drop out for a moment (log 2026-12-05 20:46, Fortnite), and acting
    // on that blip ("back to how it was", then Go max when it returned) changed both screens' modes in the middle of the game.
    if (++g_steady < 5) return;
    g_steady = 0;
    if (DeskModeAppRunning()) { g_docked = docked; return; }
    if (S.dmGameLock && GameFullscreenUp()) return;   // a full-screen game: leave the screens alone, look again later
    g_docked = docked;
    if (docked && S.dmAutoMax) {
        if (!g_haveSnap) {   // never over a saved one: what is on screen then is already Go max
            g_snap = {{}, PowerModeNow(), EnergySaverLast()}; for (auto& s : scr) g_snap.rates.push_back({s.device, s.hz});
            g_haveSnap = true; WriteAtomic(DataPath(L"dock-before.txt"), DockSnapText(g_snap));
        }
        std::thread([] { DeskModeGo(true); }).detach();
    } else if (!docked && g_haveSnap) {
        g_haveSnap = false; DeleteFileW(DataPath(L"dock-before.txt").c_str());
        if (S.dmRestore) std::thread([snap = g_snap]() mutable {
            std::lock_guard<std::recursive_mutex> lk(g_dmMu);
            if (DockSnap before, set; !OnAc() && EasyLoad(before, set)) { EasyKeep(before, set, snap); WriteAtomic(EasyFile(), EasyText(before, set)); }
            SetPowerModeFor(true, snap.mode);   // docked is always on the charger, so only its mode was changed; the battery's is left alone
            SetScreenRates(snap.rates);
            if (snap.saver == 1) EnergySaverSet(true);   // Go max only ever turns it off; one Windows turned on by itself stays
            Log(L"deskmode: back to how it was (charger mode %d, Energy saver was %d, now %d)", snap.mode, snap.saver, EnergySaverIsOn());
        }).detach();
    }
}

// DeskMode's "monitor first": the monitor at its highest rate, the built-in screen at 60 Hz, Best performance.
void DeskModeFirst() {
    std::lock_guard<std::recursive_mutex> lk(g_dmMu);
    std::vector<std::pair<ws, int>> want;
    for (auto& s : ScreenModes()) { if (s.rates.empty()) continue; want.push_back({s.device, PickRate(s, s.internal ? S.dmEasyHz : S.dmMaxMonitorHz)}); }
    DeskModePower(S.dmMaxMode, S.dmMaxSaverOff ? 0 : -1, L"monitor first"); SetScreenRates(want); Log(L"deskmode: monitor first");
}

// DeskMode's Ctrl+Alt+F: the window in front without its frame, covering its whole screen, so a game in "windowed" mode never switches the monitor's mode
// (no blink when alt-tabbing). Pressed again, the window gets its frame and place back.
// The old frame and place are kept on the window itself, so a DeskBar restart can still give them back.
static const wchar_t *kWasStyle = L"DB3.Style", *kWasFrom = L"DB3.From", *kWasTo = L"DB3.To";
static HANDLE PackXY(LONG x, LONG y) { return (HANDLE)(((ULONG_PTR)(DWORD)x << 32) | (DWORD)y); }
static POINT UnpackXY(HANDLE v) { return {(LONG)((ULONG_PTR)v >> 32), (LONG)(DWORD)(ULONG_PTR)v}; }
bool CanToggleBorderless(HWND h) { return GetPropW(h, kWasStyle) || (GetWindowLongPtrW(h, GWL_STYLE) & (WS_CAPTION | WS_THICKFRAME)); }   // false: frameless by its own doing (a game's own full screen)
void ToggleBorderless(HWND h) {
    if (!h || !IsWindow(h) || IsHungAppWindow(h)) return;
    { ws cls = ClassOf(h); if (cls == L"Progman" || cls == L"WorkerW" || cls == L"Shell_TrayWnd" || cls == L"Shell_SecondaryTrayWnd" || cls == L"Windows.UI.Core.CoreWindow" || cls == L"ApplicationFrameWindow" && !(GetWindowLongPtrW(h, GWL_STYLE) & WS_CAPTION)) return; }   // the desktop and the taskbars have no frame to take
    if (!CanToggleBorderless(h)) return;   // nothing to strip (already frameless): leave it exactly as it is
    if (HANDLE was = GetPropW(h, kWasStyle)) {
        POINT a = UnpackXY(GetPropW(h, kWasFrom)), b = UnpackXY(GetPropW(h, kWasTo)); RECT r{a.x, a.y, b.x, b.y};
        if (!MonitorFromRect(&r, MONITOR_DEFAULTTONULL)) {   // its screen has been unplugged since
            MONITORINFO m{sizeof m}; GetMonitorInfoW(MonitorFromRect(&r, MONITOR_DEFAULTTONEAREST), &m); const RECT& wk = m.rcWork;
            LONG cx = std::min(r.right - r.left, wk.right - wk.left), cy = std::min(r.bottom - r.top, wk.bottom - wk.top), x = std::clamp(r.left, wk.left, wk.right - cx), y = std::clamp(r.top, wk.top, wk.bottom - cy);
            r = {x, y, x + cx, y + cy};
        }
        SetWindowLongPtrW(h, GWL_STYLE, (LONG_PTR)was);
        SetWindowPos(h, nullptr, r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        for (auto* k : {kWasStyle, kWasFrom, kWasTo}) RemovePropW(h, k); return;
    }
    LONG_PTR st = GetWindowLongPtrW(h, GWL_STYLE); RECT r; GetWindowRect(h, &r);
    if (!SetPropW(h, kWasStyle, (HANDLE)st)) return;   // can't be remembered (an admin window): keep its frame
    SetPropW(h, kWasFrom, PackXY(r.left, r.top)); SetPropW(h, kWasTo, PackXY(r.right, r.bottom));
    MONITORINFO mi{sizeof mi}; GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi);
    SetWindowLongPtrW(h, GWL_STYLE, st & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU));
    SetWindowPos(h, nullptr, mi.rcMonitor.left, mi.rcMonitor.top, mi.rcMonitor.right - mi.rcMonitor.left, mi.rcMonitor.bottom - mi.rcMonitor.top, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
}

// The DeskMode panel (the taskbar's DeskMode button, Ctrl+Alt+D): Quick Settings opened straight on the DeskMode page; again closes it.
void OpenDeskModePanel(Wnd* from) {
    auto* q = (QuickPanel*)Panel_(Panel::Quick); if (!q) return;
    bool onIt = q->shown && !q->hiding && q->page && q->foot && !q->foot->visible;   // already showing a DeskMode page
    if (q->shown && !q->hiding && !onIt) { q->ShowDetail(MakeDisplayPage(q), true); return; }
    TogglePanel(Panel::Quick, from);
    if (q->shown && !q->hiding) q->ShowDetail(MakeDisplayPage(q), true);
}

// DeskMode's shortcuts: Ctrl+Alt+D the panel, Ctrl+Alt+M Go max, Ctrl+Alt+B Go easy. While the old DeskMode runs it owns them, and the registration simply fails.
void DeskModeHotkeysStart() {
    std::thread([] {
        bool any = false; for (int i = 0; i < 4; i++) any |= RegisterHotKey(nullptr, 0xD300 + i, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, "DMBF"[i]) != 0;
        if (!any) return;
        MSG m; while (GetMessageW(&m, nullptr, 0, 0) > 0) {
            if (m.message != WM_HOTKEY) continue;
            int id = (int)m.wParam - 0xD300;
            if (id == 0) UiPost([] { if (Bar* b = BarHere()) OpenDeskModePanel(b); });   // Ctrl+Alt+D: on the screen you are on, not always the leftmost
            else if (id == 3) { HWND fg = GetForegroundWindow(); DWORD pid = 0; GetWindowThreadProcessId(fg, &pid); if (pid != GetCurrentProcessId()) ToggleBorderless(fg); }   // never DeskBar's own windows
            else std::thread([id] { DeskModeGo(id == 1); }).detach();
        }
    }).detach();
}
