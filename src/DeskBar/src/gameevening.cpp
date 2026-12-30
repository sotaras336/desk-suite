#include "pch.h"
#include "gameevening.h"

// A preset per game, and evening brightness + night light. Both keep what was there before in a file in the data folder, written before anything changes,
// so a DeskBar restarted half way still knows the way back; and both put back only what is still as they left it.
// The hard rule: screen rates, power mode and Energy saver are never touched while a game is full screen (it broke Fortnite before).

ws GamePresetText(const GamePreset& p) { return p.exe + Fmt(L"|%d|%d|%d|%d|%d", p.lapHz, p.monHz, p.mode, p.saver, p.bright); }
bool GamePresetParse(const ws& text, GamePreset& p) {
    auto f = Split(text, L'|'); if (f.size() != 6 || f[0].empty()) return false;
    p = {Lower(f[0]), _wtoi(f[1].c_str()), _wtoi(f[2].c_str()), _wtoi(f[3].c_str()), _wtoi(f[4].c_str()), std::min(_wtoi(f[5].c_str()), 100)}; return true;
}

namespace {
// a state file: lines of tag, number, name
using Rec = std::map<std::string, std::map<ws, long long>>;
Rec Load(const ws& file) {
    Rec r; std::string text; if (!ReadAll(file, text)) return r;
    for (size_t at = 0; at < text.size();) {
        size_t end = text.find('\n', at); if (end == std::string::npos) end = text.size();
        std::string line = text.substr(at, end - at); at = end + 1;
        size_t a = line.find('\t'), b = a == std::string::npos ? a : line.find('\t', a + 1); if (b == std::string::npos) continue;
        r[line.substr(0, a)][Widen(line.substr(b + 1))] = _atoi64(line.substr(a + 1, b - a - 1).c_str());
    }
    return r;
}
void Save(const ws& file, const Rec& r) {   // nothing but the "v" notes left = no file
    std::string out; bool any = false;
    for (auto& [tag, m] : r) for (auto& [name, v] : m) { any |= tag != "v"; out += tag + "\t" + std::to_string(v) + "\t" + Narrow(name) + "\n"; }
    if (!any) { DeleteFileW(file.c_str()); return; }
    std::string had; if (!ReadAll(file, had) || had != out) WriteAtomic(file, out);
}
bool Held(Rec& r) { return !r["rate.was"].empty() || !r["mode.was"].empty() || !r["saver.was"].empty() || !r["br.was"].empty(); }

void Apply(const AutoIo& io, const GamePreset& p, Rec& r, bool power, const ws& file) {
    if (!Held(r)) r["v"][L"ac"] = io.onAc();
    bool ac = r["v"][L"ac"] != 0;   // the power mode is put back for the same source it was written for
    auto lights = p.bright >= 0 ? io.bright() : std::map<ws, int>{};   // first: a monitor can take seconds to answer
    if (power && io.fullGame()) { power = false; Log(L"preset: %s: went full screen meanwhile: screen rates and power left alone", p.exe.c_str()); }
    // the way back: the value now, unless it is still what an earlier preset set (then the older one stays)
    auto hold = [&](const std::string& what, const ws& name, long long now, long long want, long long slack) {
        auto& set = r[what + ".set"]; auto& was = r[what + ".was"]; auto s = set.find(name);
        if (s == set.end() || std::llabs(s->second - now) > slack || !was.count(name)) was[name] = now;
        set[name] = want;
    };
    std::vector<std::pair<ws, int>> rates; int mode = -1, saver = -1; std::vector<ws> lit;
    if (power) for (auto& s : io.screens()) { int hz = s.internal ? p.lapHz : p.monHz; if (hz < 0 || s.rates.empty()) continue; int to = PickRate(s, hz); hold("rate", s.device, s.hz, to, 0); rates.push_back({s.device, to}); }
    if (power && p.mode >= 0) if (int now = io.mode(ac); now >= 0) { mode = p.mode; hold("mode", L"", now, mode, 0); }
    if (power && p.saver >= 0) if (int now = io.saver(); now >= 0) { saver = p.saver; hold("saver", L"", now, saver, 0); }
    for (auto& [key, now] : lights) { hold("br", key, now, p.bright, 3); lit.push_back(key); }
    Save(file, r);   // first
    if (mode >= 0) io.setMode(ac, mode);   // the power mode before the rates: Windows reshuffles the screens when it changes
    if (saver >= 0) io.setSaver(saver == 1);
    if (!rates.empty()) io.setRates(rates);
    for (auto& k : lit) io.setBright(k, p.bright);
    // what really got set (Windows can refuse a rate), so putting back compares with that
    if (!rates.empty()) for (auto& s : io.screens()) for (auto& [dev, hz] : rates) if (dev == s.device) r["rate.set"][dev] = s.hz;
    if (mode >= 0) r["mode.set"][L""] = io.mode(ac);
    if (saver >= 0) r["saver.set"][L""] = io.saver();
    Log(L"preset: %s applied: %zu screen rate(s), power mode %d, Energy saver %d, brightness %d on %zu screen(s)", p.exe.c_str(), rates.size(), mode, saver, p.bright, lit.size());
}

void Restore(const AutoIo& io, Rec& r) {
    bool ac = r["v"][L"ac"] != 0;
    auto back = [&](const std::string& what, const ws& name, long long now) -> long long {   // -1: leave it
        auto& set = r[what + ".set"]; auto& was = r[what + ".was"]; auto s = set.find(name); auto w = was.find(name);
        return s != set.end() && w != was.end() && s->second == now && w->second != now ? w->second : -1;
    };
    // everything is read before anything is written: a power mode change can flip Energy saver
    long long mode = r["mode.set"].empty() ? -1 : back("mode", L"", io.mode(ac)), saver = r["saver.set"].empty() ? -1 : back("saver", L"", io.saver());
    std::vector<std::pair<ws, int>> rates;
    if (!r["rate.set"].empty()) for (auto& s : io.screens()) if (long long hz = back("rate", s.device, s.hz); hz > 0) rates.push_back({s.device, (int)hz});
    if (mode >= 0) io.setMode(ac, (int)mode);
    if (saver >= 0) io.setSaver(saver == 1);
    if (!rates.empty()) io.setRates(rates);
    int lit = 0;
    if (!r["br.set"].empty()) for (auto& [key, now] : io.bright()) {
        auto s = r["br.set"].find(key); auto w = r["br.was"].find(key);
        if (s != r["br.set"].end() && w != r["br.was"].end() && std::llabs(s->second - now) <= 3) { io.setBright(key, (int)w->second); lit++; }
    }
    Log(L"preset: games closed, put back %zu screen rate(s), power mode %lld, Energy saver %lld, brightness on %d screen(s) (-1 = left alone)", rates.size(), mode, saver, lit);
}
}

void GameStep(const AutoIo& io, const std::vector<GamePreset>& presets, std::set<DWORD>& old) {
    ws file = io.dir + L"\\game-before.txt"; Rec r = Load(file);
    std::set<ws> running, already;
    if (!presets.empty()) { auto procs = io.processes(); std::erase_if(old, [&](DWORD pid) { return !procs.count(pid); });   /* Windows hands a closed program's number to a new one */ for (auto& p : presets) for (auto& [pid, exe] : procs) if (exe == p.exe) { running.insert(p.exe); if (old.count(pid)) already.insert(p.exe); } }
    auto& games = r["game"];
    for (auto it = games.begin(); it != games.end();) it = running.count(it->first) ? std::next(it) : games.erase(it);
    for (auto& p : presets) {
        if (!running.count(p.exe) || games.count(p.exe)) continue;
        bool other = !games.empty(), was = already.count(p.exe) != 0, full = io.fullGame(), power = !other && !was && !full;
        if (!power) Log(L"preset: %s: screen rates and power left alone (%s)", p.exe.c_str(), full ? L"a game is full screen" : other ? L"another preset game is running" : L"it was already running");
        games[p.exe] = 1; Apply(io, p, r, power, file);
    }
    if (!games.empty()) r["v"].erase(L"gone");
    else if (!Held(r)) r.clear();
    else if (++r["v"][L"gone"] >= 2 && !io.fullGame()) { Restore(io, r); if (!io.fullGame()) r.clear(); }   // twice in a row: a game restarting itself does not flip the screens. A full-screen game that came up meanwhile blocked the rates: kept for later
    Save(file, r);
}

bool PresetHoldsPower(const ws& dir) { Rec r = Load(dir + L"\\game-before.txt"); return !r["rate.was"].empty() || !r["mode.was"].empty() || !r["saver.was"].empty(); }

bool EveningOn(int m, int from, int to) { return from < to ? m >= from && m < to : from > to && (m >= from || m < to); }
long long EveningEdge(long long now, int from, int to) { int m = (int)(now % 1440); return now - (m - (EveningOn(m, from, to) ? from : to) + 1440) % 1440; }

bool EveningStep(const AutoIo& io, bool enabled, long long now, int from, int to, int level) {
    ws file = io.dir + L"\\evening.txt"; Rec r = Load(file); bool done = true;
    ws gameFile = io.dir + L"\\game-before.txt"; Rec game = Load(gameFile); size_t taken = 0;   // the evening and the morning take a running game's brightness over: closing it leaves theirs
    auto take = [&](const ws& k) { taken += game["br.set"].erase(k) + game["br.was"].erase(k); };
    if (enabled && EveningOn((int)(now % 1440), from, to)) {
        long long edge = EveningEdge(now, from, to);
        if (r["v"][L"edge"] != edge || r["v"][L"level"] != level) r["done"].clear();
        r["v"][L"edge"] = edge; r["v"][L"level"] = level;
        if (r["v"][L"night"] != edge) {   // once an evening
            r["v"][L"night"] = edge; int n = io.night();
            if (n >= 0) { r["night.was"].emplace(L"", n); Save(file, r); io.setNight(true); }
            Log(L"evening: night light was %d, on", n);
        }
        std::vector<ws> todo; for (auto& s : io.screens()) if (!r["done"].count(s.name)) todo.push_back(s.name);
        if (!todo.empty()) {
            auto lit = io.bright(); std::vector<ws> set;
            for (auto& k : todo) {
                auto it = lit.find(k); if (it == lit.end()) { done = false; continue; }   // a monitor that does not answer yet
                long long was = it->second;   // a game preset's brightness is not the day's: take what the game will go back to
                if (auto s = game["br.set"].find(k); s != game["br.set"].end() && std::llabs(s->second - was) <= 3 && game["br.was"].count(k)) was = game["br.was"][k];
                take(k); r["br.was"].emplace(k, was); r["done"][k] = 1; set.push_back(k);   // emplace: one still held from an earlier evening is the older day value
                Log(L"evening: %s brightness %lld -> %d", k.c_str(), was, level);
            }
            Save(file, r);
            for (auto& k : set) io.setBright(k, level);
        }
    } else {
        r["done"].clear(); r["v"].erase(L"night"); r["v"].erase(L"edge");
        if (auto n = r["night.was"].find(L""); n != r["night.was"].end()) { if (!n->second && io.night() == 1) io.setNight(false); Log(L"evening: over, night light back to %lld", n->second); r["night.was"].clear(); }
        auto& was = r["br.was"];
        if (!was.empty()) {
            auto lit = io.bright();
            for (auto it = was.begin(); it != was.end();)
                if (lit.count(it->first)) { take(it->first); io.setBright(it->first, (int)it->second); Log(L"evening: over, %s brightness back to %lld", it->first.c_str(), it->second); it = was.erase(it); }
                else ++it;   // unplugged: stays noted until it is back
        }
        done = was.empty();
    }
    if (taken) Save(gameFile, game);
    Save(file, r); return done;
}

// ---------- the real PC ----------
namespace {
std::mutex g_mu;   // one step at a time: both features read and set brightness
std::atomic<bool> g_gameBusy{false}, g_eveBusy{false}; std::atomic<int> g_eveTries{0}; std::atomic<long long> g_eveAgain{0};   // again: the minute to ask a silent screen once more
std::shared_ptr<std::set<DWORD>> g_old = std::make_shared<std::set<DWORD>>(); std::set<DWORD> g_known; std::set<ws> g_names; ws g_sig, g_eveKey; HWINEVENTHOOK g_hook = nullptr;   // UI thread only

std::vector<GamePreset> Presets() {
    std::vector<GamePreset> out; if (S.dmGamePresets) for (auto& t : S.dmGames) if (GamePreset p; GamePresetParse(t, p)) out.push_back(p);
    return out;
}
std::map<DWORD, ws> Processes() {
    std::map<DWORD, ws> out; HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); if (s == INVALID_HANDLE_VALUE) return out; PROCESSENTRY32W pe{sizeof pe};
    for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) out[pe.th32ProcessID] = Lower(pe.szExeFile);
    CloseHandle(s); return out;
}
AutoIo RealIo(bool fresh = false) {   // fresh: a screen that stopped answering is left out, not given with its last value
    AutoIo io; io.dir = DataDir(); io.processes = Processes; io.fullGame = [] { return GameFullscreenUp(); }; io.screens = ScreenModes;
    io.onAc = [] { SYSTEM_POWER_STATUS s{}; return !GetSystemPowerStatus(&s) || s.ACLineStatus != 0; };
    io.mode = PowerModeFor; io.setMode = SetPowerModeFor; io.saver = EnergySaverIsOn; io.setSaver = [](bool on) { EnergySaverSet(on); };
    io.setRates = [](const std::vector<std::pair<ws, int>>& want) { SetScreenRates(want, [] { return GameFullscreenUp(); }); };
    io.bright = [fresh] { std::map<ws, int> m; for (auto& s : ScreenModes()) if (int v; BrightNow(s.device, v, fresh)) m[s.name] = v; return m; };
    io.setBright = [](const ws& name, int pct) { for (auto& s : ScreenModes()) if (s.name == name) BrightSet(s.device, pct); };
    io.night = NightLightIsOn; io.setNight = [](bool on) { if (!NightLightSet(on)) Log(L"evening: Windows did not take night light %d", on); };
    return io;
}
void RunGames() {
    if (g_gameBusy.exchange(true)) return;   // the next tick looks again
    std::thread([p = Presets(), old = g_old] { { std::lock_guard<std::mutex> l(g_mu); GameStep(RealIo(), p, *old); } g_gameBusy = false; }).detach();
}
// the earliest sign of a game: its process makes its first window, long before anything goes full screen
void CALLBACK OnCreate(HWINEVENTHOOK, DWORD, HWND h, LONG obj, LONG child, DWORD, DWORD) {
    if (obj != OBJID_WINDOW || child) return;
    DWORD pid = 0; GetWindowThreadProcessId(h, &pid); if (!pid || !g_known.insert(pid).second) return;
    if (g_names.count(Lower(FileNameOf(ExePathOfPid(pid)))) && !DeskModeAppRunning()) RunGames();
}
long long LocalMinutes() {
    SYSTEMTIME t; GetLocalTime(&t); FILETIME f{}; SystemTimeToFileTime(&t, &f);
    return (long long)((((unsigned long long)f.dwHighDateTime << 32) | f.dwLowDateTime) / 600000000ULL);
}
void NoteSeenGame() {   // for "Add a game": what has been seen full screen
    ws who; if (!GameFullscreenUp(&who)) return;
    size_t at = who.rfind(L"\" "); if (at == ws::npos) return; ws exe = who.substr(at + 2);
    if (exe.empty() || exe == L"explorer.exe" || (!S.dmSeenGames.empty() && S.dmSeenGames[0] == exe)) return;
    std::erase(S.dmSeenGames, exe); S.dmSeenGames.insert(S.dmSeenGames.begin(), exe); if (S.dmSeenGames.size() > 8) S.dmSeenGames.resize(8);
    SaveSettingsSoon();
}
}

std::vector<std::pair<ws, ws>> GameChoices() {
    std::vector<std::pair<ws, ws>> out;
    std::set<ws> have{L"", L"explorer.exe", L"applicationframehost.exe", L"systemsettings.exe", L"textinputhost.exe", L"deskbar.exe", L"deskdrawer.exe", L"desktune.exe", L"chrome.exe", L"msedge.exe", L"firefox.exe"};
    for (auto& t : S.dmGames) if (GamePreset p; GamePresetParse(t, p)) have.insert(p.exe);
    auto add = [&](const ws& exe, const ws& label) { if (out.size() < 14 && have.insert(exe).second) out.push_back({exe, label}); };
    for (auto& e : S.dmSeenGames) add(e, e);
    if (auto snap = WinSnapshot()) for (auto& w : snap->list) { ws exe = Lower(FileNameOf(w.exe)); add(exe, w.title.empty() ? exe : w.title.substr(0, 40) + L"  (" + exe + L")"); }
    return out;
}

void AutoPresetsTick() {
    auto presets = Presets(); ws sig; for (auto& p : presets) sig += p.exe + L"|";
    if (sig != g_sig) {   // the list changed (or DeskBar just started): what runs now was "already running"
        g_sig = sig; g_names.clear(); for (auto& p : presets) g_names.insert(p.exe);
        g_old = std::make_shared<std::set<DWORD>>(); for (auto& [pid, e] : Processes()) g_old->insert(pid); g_known = *g_old;   // a new set: a running step keeps its own
    }
    if (!presets.empty() && !g_hook) g_hook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_CREATE, nullptr, OnCreate, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    else if (presets.empty() && g_hook) { UnhookWinEvent(g_hook); g_hook = nullptr; }
    if (g_known.size() > 4000) g_known.clear();
    if ((!presets.empty() || FileExists(DataPath(L"game-before.txt"))) && !DeskModeAppRunning()) RunGames();
    if (S.dmGamePresets) NoteSeenGame();
    if (g_eveBusy) return;   // a running step ends first, so it cannot cancel the next one's tries
    if (!S.dmEvening && !FileExists(DataPath(L"evening.txt"))) { g_eveKey.clear(); return; }
    bool enabled = S.dmEvening; int from = S.dmEveningFrom, to = S.dmEveningTo, level = S.dmEveningBright; long long now = LocalMinutes();
    bool on = enabled && EveningOn((int)(now % 1440), from, to);
    ws key = Fmt(L"%d %lld %d ", on, on ? EveningEdge(now, from, to) : 0LL, level) + MonSignature();
    if (key != g_eveKey) { g_eveKey = key; g_eveTries = 12; g_eveAgain = 0; }   // a change of hour, level or screens: act once (a slow monitor gets ~25 s to answer)
    else if (g_eveTries <= 0 && g_eveAgain && now >= g_eveAgain) g_eveTries = 1;   // still silent (dark at 07:00): one more look every 5 minutes
    if (g_eveTries <= 0) return;
    if (S.dmGameLock && GameFullscreenUp()) return;   // "Hands off during games": the change waits until the game is over
    g_eveBusy = true; --g_eveTries;
    std::thread([=] { { std::lock_guard<std::mutex> l(g_mu); if (EveningStep(RealIo(true), enabled, now, from, to, level)) { g_eveTries = 0; g_eveAgain = 0; } else g_eveAgain = now + 5; } g_eveBusy = false; }).detach();
}
