#include "pch.h"
#include "core.h"
#include <bcrypt.h>

// ================= strings / paths =================
ws Widen(const std::string& u) {
    if (u.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, u.data(), (int)u.size(), nullptr, 0);
    ws w(n, 0); MultiByteToWideChar(CP_UTF8, 0, u.data(), (int)u.size(), w.data(), n); return w;
}
std::string Narrow(const ws& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string u(n, 0); WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), u.data(), n, nullptr, nullptr); return u;
}
ws Fmt(const wchar_t* f, ...) {
    va_list va; va_start(va, f);
    wchar_t buf[1024]; int n = _vsnwprintf_s(buf, _TRUNCATE, f, va); va_end(va);
    return n < 0 ? ws(buf) : ws(buf, n);
}
ws Lower(const ws& s) { ws r = s; for (auto& c : r) c = (wchar_t)(uintptr_t)CharLowerW((LPWSTR)(uintptr_t)c); return r; }
bool EqI(const ws& a, const ws& b) { return a.size() == b.size() && _wcsicmp(a.c_str(), b.c_str()) == 0; }
bool StartsI(const ws& s, const ws& p) { return s.size() >= p.size() && _wcsnicmp(s.c_str(), p.c_str(), p.size()) == 0; }
bool ContainsI(const ws& s, const ws& p) { return p.empty() || Lower(s).find(Lower(p)) != ws::npos; }
ws Trim(const ws& s) {
    size_t a = 0, b = s.size();
    while (a < b && iswspace(s[a])) a++;
    while (b > a && iswspace(s[b - 1])) b--;
    return s.substr(a, b - a);
}
std::vector<ws> Split(const ws& s, wchar_t sep) {
    std::vector<ws> r; size_t i = 0;
    for (;;) { size_t j = s.find(sep, i); if (j == ws::npos) { r.push_back(s.substr(i)); break; } r.push_back(s.substr(i, j - i)); i = j + 1; }
    return r;
}
ws ExpandEnv(const ws& s) {
    DWORD n = ExpandEnvironmentStringsW(s.c_str(), nullptr, 0); if (!n) return s;
    ws r(n, 0); ExpandEnvironmentStringsW(s.c_str(), r.data(), n); r.resize(n - 1); return r;
}
ws FileNameOf(const ws& p) { size_t i = p.find_last_of(L"\\/"); return i == ws::npos ? p : p.substr(i + 1); }
ws DirOf(const ws& p) { size_t i = p.find_last_of(L"\\/"); return i == ws::npos ? ws() : p.substr(0, i); }
ws StemOf(const ws& p) { ws f = FileNameOf(p); size_t i = f.find_last_of(L'.'); return i == ws::npos || i == 0 ? f : f.substr(0, i); }
ws ExtOf(const ws& p) { ws f = FileNameOf(p); size_t i = f.find_last_of(L'.'); return i == ws::npos ? ws() : Lower(f.substr(i)); }
ws KnownFolder(REFKNOWNFOLDERID id) {
    PWSTR p = nullptr; ws r;
    if (SUCCEEDED(SHGetKnownFolderPath(id, KF_FLAG_DONT_VERIFY, nullptr, &p))) r = p;
    CoTaskMemFree(p); return r;
}
ws DataDir() {
    static ws d = [] {
        wchar_t e[MAX_PATH]; ws r;
        if (GetEnvironmentVariableW(L"DB3_DATA", e, MAX_PATH)) r = e;
        else r = KnownFolder(FOLDERID_LocalAppData) + L"\\DeskBar3";
        SHCreateDirectoryExW(nullptr, r.c_str(), nullptr); return r;
    }();
    return d;
}
ws DataPath(const wchar_t* leaf) { return DataDir() + L"\\" + leaf; }
bool FileExists(const ws& p) { DWORD a = GetFileAttributesW(p.c_str()); return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY); }
bool DirExists(const ws& p) { DWORD a = GetFileAttributesW(p.c_str()); return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY); }
bool ReadAll(const ws& path, std::string& out) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{}; GetFileSizeEx(h, &sz); out.resize((size_t)sz.QuadPart);
    DWORD got = 0; bool ok = out.empty() || ReadFile(h, out.data(), (DWORD)out.size(), &got, nullptr);
    CloseHandle(h); out.resize(got); return ok;
}
bool WriteAtomic(const ws& path, const std::string& data) {
    ws tmp = path + L".tmp";
    HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD put = 0; bool ok = (data.empty() || WriteFile(h, data.data(), (DWORD)data.size(), &put, nullptr)) && FlushFileBuffers(h);   // flushed before the rename: a power cut must not leave an empty settings file
    CloseHandle(h);
    return ok && MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
}
uint64_t Now() { return GetTickCount64(); }
uint64_t Sha1Prefix(const ws& s) {
    ws l = Lower(s); BCRYPT_ALG_HANDLE alg = nullptr; uint8_t hash[20] = {};
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA1_ALGORITHM, nullptr, 0) == 0) {
        BCryptHash(alg, nullptr, 0, (PUCHAR)l.data(), (ULONG)(l.size() * 2), hash, 20); BCryptCloseAlgorithmProvider(alg, 0);
    }
    uint64_t v = 0; for (int i = 0; i < 8; i++) v = (v << 8) | hash[i]; return v;
}
ws Hex16(uint64_t v) { wchar_t b[20]; swprintf_s(b, L"%016llx", v); return b; }

// ================= log =================
static std::mutex g_logMu; static std::deque<std::string> g_logQ; static HANDLE g_logEv; static ws g_logPath;
static FILETIME g_procStart;
static void LogWriter() {
    for (;;) {
        WaitForSingleObject(g_logEv, INFINITE);
        std::deque<std::string> q; { std::lock_guard<std::mutex> l(g_logMu); q.swap(g_logQ); }
        if (q.empty()) continue;
        HANDLE h = CreateFileW(g_logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE) continue;
        for (auto& s : q) { DWORD w; WriteFile(h, s.data(), (DWORD)s.size(), &w, nullptr); }
        CloseHandle(h);
    }
}
void LogInit(bool fresh) {
    g_logPath = DataPath(L"deskbar3.log");
    if (fresh) { WIN32_FILE_ATTRIBUTE_DATA d{}; if (GetFileAttributesExW(g_logPath.c_str(), GetFileExInfoStandard, &d) && d.nFileSizeLow > 512 * 1024) DeleteFileW(g_logPath.c_str()); }
    FILETIME a, b, c; GetProcessTimes(GetCurrentProcess(), &g_procStart, &a, &b, &c);
    g_logEv = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    std::thread(LogWriter).detach();
}
void Log(const wchar_t* f, ...) {
    va_list va; va_start(va, f);
    wchar_t buf[1500]; _vsnwprintf_s(buf, _TRUNCATE, f, va); va_end(va);
    SYSTEMTIME t; GetLocalTime(&t);
    wchar_t line[1700]; swprintf_s(line, L"%02d:%02d:%02d.%03d [%lu] %s\r\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, GetCurrentProcessId(), buf);
    if (!g_logEv) return;
    { std::lock_guard<std::mutex> l(g_logMu); if (g_logQ.size() < 2000) g_logQ.push_back(Narrow(line)); }
    SetEvent(g_logEv);
}
void Boot(const wchar_t* step) {
    FILETIME n; GetSystemTimeAsFileTime(&n);
    uint64_t a = ((uint64_t)n.dwHighDateTime << 32 | n.dwLowDateTime), b = ((uint64_t)g_procStart.dwHighDateTime << 32 | g_procStart.dwLowDateTime);
    Log(L"boot %s +%llu ms", step, (a - b) / 10000);
}

// ================= UI thread =================
const UINT WM_UIPOST = WM_APP + 1;
static HWND g_ui; static DWORD g_uiTid;
static std::mutex g_uiMu; static std::deque<std::function<void()>> g_uiQ;
static std::map<UINT_PTR, std::function<void()>> g_timers; static std::atomic<UINT_PTR> g_nextTimer{100};
static LRESULT CALLBACK UiProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_UIPOST) {
        for (;;) {
            std::function<void()> f; { std::lock_guard<std::mutex> lk(g_uiMu); if (g_uiQ.empty()) break; f = std::move(g_uiQ.front()); g_uiQ.pop_front(); }
            f();
        }
        return 0;
    }
    if (m == WM_TIMER) {
        auto it = g_timers.find(w);
        if (it != g_timers.end()) { auto f = it->second; f(); }   // copy: callback may kill its own timer
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}
void UiInit() {
    g_uiTid = GetCurrentThreadId();
    WNDCLASSW wc{}; wc.lpfnWndProc = UiProc; wc.hInstance = GetModuleHandleW(nullptr); wc.lpszClassName = L"DB3.Ui";
    RegisterClassW(&wc);
    g_ui = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, wc.hInstance, nullptr);
    timeBeginPeriod(1);
}
bool OnUiThread() { return GetCurrentThreadId() == g_uiTid; }
HWND UiHwnd() { return g_ui; }
void UiPost(std::function<void()> f) {
    { std::lock_guard<std::mutex> l(g_uiMu); g_uiQ.push_back(std::move(f)); }
    PostMessageW(g_ui, WM_UIPOST, 0, 0);
}
UINT_PTR UiTimer(UINT ms, std::function<void()> f) {
    UINT_PTR id = g_nextTimer++;
    // g_timers is the UI thread's alone (unlocked), and SetTimer on g_ui fails from another thread: a timer asked for from a worker (a Bluetooth or Wi-Fi answer,
    // the installer check) is set up on the UI thread instead. The id is handed out now, so a later UiKillTimer, posted after this, still finds it.
    if (g_ui && !OnUiThread()) { UiPost([id, ms, f = std::move(f)]() mutable { g_timers[id] = std::move(f); SetTimer(g_ui, id, ms, nullptr); }); return id; }
    g_timers[id] = std::move(f); SetTimer(g_ui, id, ms, nullptr); return id;
}
void UiKillTimer(UINT_PTR id) { if (g_ui && !OnUiThread()) { UiPost([id] { UiKillTimer(id); }); return; } KillTimer(g_ui, id); g_timers.erase(id); }
void UiOnce(UINT ms, std::function<void()> f) {
    auto id = std::make_shared<UINT_PTR>(0);
    *id = UiTimer(ms, [id, f = std::move(f)] { UiKillTimer(*id); f(); });
}

// ================= JSON =================
namespace {
// Never reads past the end and never throws: a settings file cut short (a crash, a full disk, a sync tool) used to throw out_of_range
// from the \u code below, which crashed DeskBar at every start until the supervisor gave up. `bad` says the text was not well-formed.
struct JP {
    const std::string& s; size_t i = 0; bool bad = false; int depth = 0;
    char at(size_t k) const { return k < s.size() ? s[k] : '\0'; }
    unsigned hex4(size_t k) { unsigned v = 0; for (size_t n = 0; n < 4; n++) { char c = at(k + n); int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1; if (d < 0) { bad = true; return 0xFFFD; } v = v * 16 + d; } return v; }
    void ws_() { while (i < s.size() && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n' || (unsigned char)s[i] == 0xEF || (unsigned char)s[i] == 0xBB || (unsigned char)s[i] == 0xBF)) i++; }
    ws str() {
        std::string out; i++;   // opening quote
        while (i < s.size() && s[i] != '"') {
            if (s[i] == '\\' && i + 1 < s.size()) {
                char c = s[++i];
                switch (c) {
                case 'n': out += '\n'; break; case 't': out += '\t'; break; case 'r': out += '\r'; break; case 'b': out += '\b'; break; case 'f': out += '\f'; break;
                case 'u': {
                    unsigned cp = hex4(i + 1); i += 4;
                    if (cp >= 0xD800 && cp < 0xDC00 && at(i + 1) == '\\' && at(i + 2) == 'u') { unsigned lo = hex4(i + 3); i += 6; cp = lo >= 0xDC00 && lo < 0xE000 ? 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00) : 0xFFFD; }
                    wchar_t w[2]; int n = 0; if (cp >= 0x10000 && cp <= 0x10FFFF) { cp -= 0x10000; w[0] = (wchar_t)(0xD800 + (cp >> 10)); w[1] = (wchar_t)(0xDC00 + (cp & 0x3FF)); n = 2; } else { w[0] = (wchar_t)(cp < 0x10000 ? cp : 0xFFFD); n = 1; }
                    out += Narrow(ws(w, n)); break;
                }
                default: out += c;
                }
            } else out += s[i];
            i++;
        }
        if (i >= s.size()) bad = true;   // no closing quote
        i++; return Widen(out);
    }
    Json val() {
        ws_(); Json j; if (i >= s.size()) { bad = true; return j; }
        if (++depth > 200) { bad = true; i = s.size(); depth--; return j; }   // a broken file of "[[[[..." must not run the stack out
        char c = s[i];
        if (c == '{') {
            j.t = Json::Obj; i++; ws_();
            while (i < s.size() && s[i] != '}') { ws_(); if (at(i) != '"') { bad = true; break; } ws k = str(); ws_(); if (at(i) == ':') i++; else bad = true; j.o.emplace_back(k, val()); ws_(); if (at(i) == ',') i++; else if (at(i) != '}') { bad = true; break; } ws_(); }
            if (at(i) != '}') bad = true; i++;
        } else if (c == '[') {
            j.t = Json::Arr; i++; ws_();
            while (i < s.size() && s[i] != ']') { size_t was = i; j.a.push_back(val()); ws_(); if (at(i) == ',') i++; else if (at(i) != ']') { bad = true; break; } ws_(); if (i == was) { bad = true; break; } }
            if (at(i) != ']') bad = true; i++;
        } else if (c == '"') { j.t = Json::Str; j.s = str(); }
        else if (s.compare(i, 4, "true") == 0) { j.t = Json::Bool; j.b = true; i += 4; }
        else if (s.compare(i, 5, "false") == 0) { j.t = Json::Bool; i += 5; }
        else if (s.compare(i, 4, "null") == 0) { i += 4; }
        else { const char* b = s.c_str() + i; char* e; j.n = strtod(b, &e); j.t = Json::Num; if (e == b) { bad = true; i++; } else i += (size_t)(e - b); }
        depth--; return j;
    }
};
void DumpStr(std::string& o, const ws& w) {
    o += '"';
    for (char c : Narrow(w)) {
        switch (c) { case '"': o += "\\\""; break; case '\\': o += "\\\\"; break; case '\n': o += "\\n"; break; case '\r': o += "\\r"; break; case '\t': o += "\\t"; break;
        default: if ((unsigned char)c < 0x20) { char b[8]; sprintf_s(b, "\\u%04x", c); o += b; } else o += c; }
    }
    o += '"';
}
void DumpJ(const Json& j, std::string& o, int ind, int lvl) {
    auto nl = [&](int l) { if (ind) { o += '\n'; o.append((size_t)l * ind, ' '); } };
    switch (j.t) {
    case Json::Null: o += "null"; break;
    case Json::Bool: o += j.b ? "true" : "false"; break;
    case Json::Num: { char b[40]; if (j.n == (long long)j.n) sprintf_s(b, "%lld", (long long)j.n); else sprintf_s(b, "%.17g", j.n); o += b; break; }
    case Json::Str: DumpStr(o, j.s); break;
    case Json::Arr: if (j.a.empty()) { o += "[]"; break; } o += '['; for (size_t k = 0; k < j.a.size(); k++) { nl(lvl + 1); DumpJ(j.a[k], o, ind, lvl + 1); if (k + 1 < j.a.size()) o += ','; } nl(lvl); o += ']'; break;
    case Json::Obj: if (j.o.empty()) { o += "{}"; break; } o += '{'; for (size_t k = 0; k < j.o.size(); k++) { nl(lvl + 1); DumpStr(o, j.o[k].first); o += ind ? ": " : ":"; DumpJ(j.o[k].second, o, ind, lvl + 1); if (k + 1 < j.o.size()) o += ','; } nl(lvl); o += '}'; break;
    }
}
}
Json Json::Parse(const std::string& u8, bool* ok) { JP p{u8}; Json j = p.val(); p.ws_(); if (ok) *ok = !p.bad && p.i >= u8.size(); return j; }
std::string Json::Dump(int indent) const { std::string o; DumpJ(*this, o, indent, 0); return o; }
const Json* Json::Find(const wchar_t* k) const { for (auto& p : o) if (p.first == k) return &p.second; return nullptr; }
Json& Json::Set(const wchar_t* k, Json v) {
    t = Obj; for (auto& p : o) if (p.first == k) { p.second = std::move(v); return p.second; }
    o.emplace_back(k, std::move(v)); return o.back().second;
}

// ================= settings =================
Settings S;
static ULONGLONG g_setStamp; static UINT_PTR g_saveTimer;
static std::vector<ws> StrList(const Json* j) { std::vector<ws> r; if (j && j->t == Json::Arr) for (auto& e : j->a) if (e.t == Json::Str) r.push_back(e.s); return r; }
static Json ListJ(const std::vector<ws>& v) { Json a = Json::A(); for (auto& s : v) a.a.push_back(Json::S(s)); return a; }
static bool BoolOf(const Json* j, bool d) { return j && j->t == Json::Bool ? j->b : d; }
static void ApplySettings(const Json& j) {
    if (j.t != Json::Obj) return;
    S.taskbarPins = StrList(j.Find(L"TaskbarPins")); S.pinsImported = BoolOf(j.Find(L"PinsImported"), false);
    S.winNumberKeys = BoolOf(j.Find(L"WinNumberKeys"), true); S.winKeyOpensStart = BoolOf(j.Find(L"WinKeyOpensStart"), true); S.mouseBridge = BoolOf(j.Find(L"MouseBridge"), true);
    if (auto p = j.Find(L"EdgeResistance")) if (p->t == Json::Num) S.edgeResistance = (int)p->n;
    for (auto [k, v] : std::initializer_list<std::pair<const wchar_t*, int*>>{{L"DmMaxLaptopHz", &S.dmMaxLaptopHz}, {L"DmMaxMonitorHz", &S.dmMaxMonitorHz}, {L"DmMaxMode", &S.dmMaxMode}, {L"DmEasyHz", &S.dmEasyHz}, {L"DmEasyMode", &S.dmEasyMode}})
        if (auto p = j.Find(k)) if (p->t == Json::Num) *v = (int)p->n;
    { auto p = j.Find(L"DmEasyMonitorHz"); S.dmEasyMonitorHz = p && p->t == Json::Num ? (int)p->n : S.dmEasyHz; }   // older settings had one Go easy rate for every screen
    S.dmMaxSaverOff = BoolOf(j.Find(L"DmMaxSaverOff"), true); S.dmEasySaverOn = BoolOf(j.Find(L"DmEasySaverOn"), true);
    S.dmEasyUnplug = BoolOf(j.Find(L"DmEasyUnplug"), false); S.dmStayAwake = BoolOf(j.Find(L"DmStayAwake"), false); S.battRemind = BoolOf(j.Find(L"BatteryReminders"), false);
    S.dmGamePresets = BoolOf(j.Find(L"DmGamePresets"), false); S.dmEvening = BoolOf(j.Find(L"DmEvening"), false); S.dmGames = StrList(j.Find(L"DmGames")); S.dmSeenGames = StrList(j.Find(L"DmSeenGames"));
    for (auto [k, v] : std::initializer_list<std::pair<const wchar_t*, int*>>{{L"DmEveningFrom", &S.dmEveningFrom}, {L"DmEveningTo", &S.dmEveningTo}, {L"DmEveningBright", &S.dmEveningBright}}) if (auto p = j.Find(k)) if (p->t == Json::Num) *v = (int)p->n;
    S.snapOnRelease = BoolOf(j.Find(L"SnapOnRelease"), true); S.snapLayouts = BoolOf(j.Find(L"SnapLayouts"), false); S.keepSizeRatio = BoolOf(j.Find(L"KeepSizeRatio"), true);
    S.rescueWindows = BoolOf(j.Find(L"RescueWindows"), true); S.popupsFollowOwner = BoolOf(j.Find(L"PopupsFollowOwner"), true); S.dmAutoMax = BoolOf(j.Find(L"DmAutoMax"), true); S.dmRestore = BoolOf(j.Find(L"DmRestore"), true); S.dmGameLock = BoolOf(j.Find(L"DmGameLock"), true); S.dmF11Borderless = BoolOf(j.Find(L"DmF11Borderless"), true); S.dmButton = BoolOf(j.Find(L"DmButton"), true); S.showMedia = BoolOf(j.Find(L"ShowMedia"), true);
    S.showBatteryPercent = BoolOf(j.Find(L"ShowBatteryPercent"), true);
    S.hoverMagnify = BoolOf(j.Find(L"HoverMagnify"), false);
    S.taskProgress = BoolOf(j.Find(L"TaskProgress"), false); S.notifDot = BoolOf(j.Find(L"NotifDot"), false);
    S.taskViewButton = BoolOf(j.Find(L"TaskViewButton"), false); S.notifCentre = BoolOf(j.Find(L"NotifCentre"), true); S.notifBell = BoolOf(j.Find(L"NotifBell"), false); S.clipHistory = BoolOf(j.Find(L"ClipHistory"), true); S.clipWinV = BoolOf(j.Find(L"ClipWinV"), true);
    S.widgets = StrList(j.Find(L"Widgets"));
    S.updateCheck = BoolOf(j.Find(L"UpdateCheck"), true); S.bugReports = BoolOf(j.Find(L"BugReports"), false); if (auto p = j.Find(L"BtLagMs")) if (p->t == Json::Num) S.btLagMs = std::clamp((int)p->n, 0, 500); if (auto p = j.Find(L"UpdateLast")) if (p->t == Json::Num) S.updateLast = p->n;
    if (auto p = j.Find(L"UpdateKnown")) if (p->t == Json::Str) S.updateKnown = p->s;
    S.mirrorDevices = StrList(j.Find(L"MirrorDevices"));
    S.soundFollow = BoolOf(j.Find(L"SoundFollowsDesk"), false);
    if (auto p = j.Find(L"SoundAtDesk")) if (p->t == Json::Str) S.soundDesk = p->s;
    if (auto p = j.Find(L"SoundAway")) if (p->t == Json::Str) S.soundAway = p->s;
    S.quickFolders = StrList(j.Find(L"QuickFolders")); S.foldersInit = BoolOf(j.Find(L"FoldersInit"), !S.quickFolders.empty());
    S.startPins = StrList(j.Find(L"StartPins")); S.startPinsInit = BoolOf(j.Find(L"StartPinsInit"), !S.startPins.empty()); S.startPinsImported = BoolOf(j.Find(L"StartPinsImported"), false);
    S.pinnedRecents = StrList(j.Find(L"PinnedRecents")); S.hiddenRecents = StrList(j.Find(L"HiddenRecents"));
    S.promotedTrayIcons = StrList(j.Find(L"PromotedTrayIcons")); S.trayImported = BoolOf(j.Find(L"TrayImported"), false);
    if (auto t = j.Find(L"Theme")) if (t->t == Json::Str) S.theme = t->s;
    if (ws shared = SharedThemeRead(); !shared.empty()) S.theme = shared;   // Desk 4.0: one theme for the suite (deskapps.cpp)
    SetTheme(S.theme);
    S.launchCounts.clear();
    if (auto lc = j.Find(L"LaunchCounts")) if (lc->t == Json::Obj) for (auto& p : lc->o) S.launchCounts[p.first] = (int)p.second.n;
}
// settings.json is kept twice: the file itself and settings.bak.json, the copy from the save before. A file that can't be read (cut short,
// zeros after a power cut, a bad hand edit, a sync tool's conflict) is set aside as settings.broken.json and the copy is used: pins, Start
// and the theme survive instead of starting over (and the next save no longer writes the defaults over what was there).
static bool g_setRecovered = false;
bool SettingsRecovered() { return g_setRecovered; }
static bool ReadSettingsFile(const ws& path, Json& out) { std::string raw; if (!ReadAll(path, raw)) return false; bool ok = false; out = Json::Parse(raw, &ok); return ok && out.t == Json::Obj; }
void LoadSettings() {
    std::string raw; ws path = DataPath(L"settings.json"), bak = DataPath(L"settings.bak.json"); Json j;
    if (FileExists(path)) {
        if (ReadSettingsFile(path, j)) ApplySettings(j);
        else {
            MoveFileExW(path.c_str(), DataPath(L"settings.broken.json").c_str(), MOVEFILE_REPLACE_EXISTING);
            if (ReadSettingsFile(bak, j)) { ApplySettings(j); CopyFileW(bak.c_str(), path.c_str(), FALSE); Log(L"settings.json could not be read: set aside as settings.broken.json, the copy from the save before is used"); }
            else { ApplySettings(Json::O()); Log(L"settings.json could not be read and there is no good copy: set aside as settings.broken.json, starting from the defaults"); }
            g_setRecovered = true;
        }
    } else {   // first run: take what DeskBar2 had
        ws old = KnownFolder(FOLDERID_LocalAppData) + L"\\DeskBar2\\settings.json";
        if (ReadAll(old, raw)) { ApplySettings(Json::Parse(raw)); Log(L"settings imported from DeskBar2"); }
        else if (ReadSettingsFile(bak, j)) { ApplySettings(j); Log(L"settings.json was missing: the copy from the save before is used"); g_setRecovered = true; }
    }
    WIN32_FILE_ATTRIBUTE_DATA d{}; if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &d)) g_setStamp = ((ULONGLONG)d.ftLastWriteTime.dwHighDateTime << 32) | d.ftLastWriteTime.dwLowDateTime;
    SharedThemeFirst(S.theme);   // nothing ever chosen: Windows' app mode, once, before the first window (deskapps.cpp)
    if (ThemeIdNow().empty()) { if (ws shared = SharedThemeRead(); !shared.empty()) S.theme = shared; SetTheme(S.theme); }
}
void SaveSettingsNow() {
    Json j = Json::O();
    j.Set(L"TaskbarPins", ListJ(S.taskbarPins)); j.Set(L"PinsImported", Json::B(S.pinsImported));
    j.Set(L"WinNumberKeys", Json::B(S.winNumberKeys)); j.Set(L"WinKeyOpensStart", Json::B(S.winKeyOpensStart)); j.Set(L"MouseBridge", Json::B(S.mouseBridge)); j.Set(L"EdgeResistance", Json::N(S.edgeResistance));
    j.Set(L"SnapOnRelease", Json::B(S.snapOnRelease)); j.Set(L"SnapLayouts", Json::B(S.snapLayouts)); j.Set(L"KeepSizeRatio", Json::B(S.keepSizeRatio)); j.Set(L"RescueWindows", Json::B(S.rescueWindows)); j.Set(L"DmAutoMax", Json::B(S.dmAutoMax)); j.Set(L"DmRestore", Json::B(S.dmRestore)); j.Set(L"DmGameLock", Json::B(S.dmGameLock)); j.Set(L"DmF11Borderless", Json::B(S.dmF11Borderless)); j.Set(L"DmButton", Json::B(S.dmButton)); j.Set(L"DmMaxLaptopHz", Json::N(S.dmMaxLaptopHz)); j.Set(L"DmMaxMonitorHz", Json::N(S.dmMaxMonitorHz)); j.Set(L"DmMaxMode", Json::N(S.dmMaxMode)); j.Set(L"DmEasyHz", Json::N(S.dmEasyHz)); j.Set(L"DmEasyMonitorHz", Json::N(S.dmEasyMonitorHz)); j.Set(L"DmEasyMode", Json::N(S.dmEasyMode)); j.Set(L"DmMaxSaverOff", Json::B(S.dmMaxSaverOff)); j.Set(L"DmEasySaverOn", Json::B(S.dmEasySaverOn)); j.Set(L"PopupsFollowOwner", Json::B(S.popupsFollowOwner));
    j.Set(L"ShowMedia", Json::B(S.showMedia)); j.Set(L"ShowBatteryPercent", Json::B(S.showBatteryPercent));
    j.Set(L"DmEasyUnplug", Json::B(S.dmEasyUnplug)); j.Set(L"DmStayAwake", Json::B(S.dmStayAwake)); j.Set(L"BatteryReminders", Json::B(S.battRemind));
    j.Set(L"DmGamePresets", Json::B(S.dmGamePresets)); j.Set(L"DmEvening", Json::B(S.dmEvening)); j.Set(L"DmGames", ListJ(S.dmGames)); j.Set(L"DmSeenGames", ListJ(S.dmSeenGames));
    j.Set(L"DmEveningFrom", Json::N(S.dmEveningFrom)); j.Set(L"DmEveningTo", Json::N(S.dmEveningTo)); j.Set(L"DmEveningBright", Json::N(S.dmEveningBright));
    j.Set(L"HoverMagnify", Json::B(S.hoverMagnify));
    j.Set(L"TaskProgress", Json::B(S.taskProgress)); j.Set(L"NotifDot", Json::B(S.notifDot));
    j.Set(L"TaskViewButton", Json::B(S.taskViewButton)); j.Set(L"NotifCentre", Json::B(S.notifCentre)); j.Set(L"NotifBell", Json::B(S.notifBell)); j.Set(L"ClipHistory", Json::B(S.clipHistory)); j.Set(L"ClipWinV", Json::B(S.clipWinV));
    j.Set(L"Widgets", ListJ(S.widgets)); j.Set(L"UpdateCheck", Json::B(S.updateCheck)); j.Set(L"BugReports", Json::B(S.bugReports)); j.Set(L"BtLagMs", Json::N(S.btLagMs)); j.Set(L"UpdateLast", Json::N(S.updateLast)); j.Set(L"UpdateKnown", Json::S(S.updateKnown));
    j.Set(L"MirrorDevices", ListJ(S.mirrorDevices));
    j.Set(L"SoundFollowsDesk", Json::B(S.soundFollow)); j.Set(L"SoundAtDesk", Json::S(S.soundDesk)); j.Set(L"SoundAway", Json::S(S.soundAway));
    j.Set(L"QuickFolders", ListJ(S.quickFolders)); j.Set(L"FoldersInit", Json::B(S.foldersInit));
    j.Set(L"StartPins", ListJ(S.startPins)); j.Set(L"StartPinsInit", Json::B(S.startPinsInit)); j.Set(L"StartPinsImported", Json::B(S.startPinsImported));
    j.Set(L"PinnedRecents", ListJ(S.pinnedRecents)); j.Set(L"HiddenRecents", ListJ(S.hiddenRecents));
    j.Set(L"PromotedTrayIcons", ListJ(S.promotedTrayIcons)); j.Set(L"TrayImported", Json::B(S.trayImported)); j.Set(L"Theme", Json::S(S.theme));
    Json lc = Json::O(); for (auto& p : S.launchCounts) lc.Set(p.first.c_str(), Json::N(p.second));
    j.Set(L"LaunchCounts", lc);
    ws path = DataPath(L"settings.json");
    { Json cur; if (ReadSettingsFile(path, cur)) CopyFileW(path.c_str(), DataPath(L"settings.bak.json").c_str(), FALSE); }   // the save before becomes the spare copy (only a good one)
    WriteAtomic(path, j.Dump(2));
    WIN32_FILE_ATTRIBUTE_DATA d{}; if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &d)) g_setStamp = ((ULONGLONG)d.ftLastWriteTime.dwHighDateTime << 32) | d.ftLastWriteTime.dwLowDateTime;
}
void SaveSettingsSoon() {
    if (g_saveTimer) UiKillTimer(g_saveTimer);
    g_saveTimer = UiTimer(400, [] { UiKillTimer(g_saveTimer); g_saveTimer = 0; SaveSettingsNow(); });
}
bool SettingsFileChanged() {
    WIN32_FILE_ATTRIBUTE_DATA d{}; if (!GetFileAttributesExW(DataPath(L"settings.json").c_str(), GetFileExInfoStandard, &d)) return false;
    ULONGLONG t = ((ULONGLONG)d.ftLastWriteTime.dwHighDateTime << 32) | d.ftLastWriteTime.dwLowDateTime;
    if (t == g_setStamp) return false;
    LoadSettings(); return true;
}

// ================= palette =================
static void ToHsl(float r, float g, float b, float& h, float& s, float& l) {
    float mx = std::max({r, g, b}), mn = std::min({r, g, b}); l = (mx + mn) / 2; h = s = 0;
    if (mx == mn) return;
    float d = mx - mn; s = l > 0.5f ? d / (2 - mx - mn) : d / (mx + mn);
    if (mx == r) h = (g - b) / d + (g < b ? 6 : 0); else if (mx == g) h = (b - r) / d + 2; else h = (r - g) / d + 4;
    h *= 60;
}
static float Hue2(float p, float q, float t) {
    if (t < 0) t += 1; if (t > 1) t -= 1;
    if (t < 1.f / 6) return p + (q - p) * 6 * t; if (t < .5f) return q; if (t < 2.f / 3) return p + (q - p) * (2.f / 3 - t) * 6; return p;
}
const ThemeDef kThemes[] = {
    {L"pink", L"Pink", 336, true, 0}, {L"blue", L"Blue", -1, false, 0}, {L"purple", L"Purple", 268, false, 0}, {L"teal", L"Teal", 176, false, 0},
    {L"green", L"Green", 140, false, 0}, {L"orange", L"Orange", 26, false, 0}, {L"red", L"Red", 354, false, 0},
    {L"black", L"Black", -1, false, 1}, {L"white", L"White", -1, false, 2}, {L"glass", L"Glass", -1, false, 3},
    {L"dark", L"Dark", 250, false, 0, 1, 0.06f, 0, 223}, {L"light", L"Light", 212, false, 2},   // dark = "custom:250:54:100:6:0:223"; light = White with very light blue backgrounds (kind 2 with a hue)
};
const int kThemeCount = (int)(sizeof kThemes / sizeof kThemes[0]);
#ifdef PINK
static const ThemeDef* g_theme = &kThemes[0];
#else
static const ThemeDef* g_theme = &kThemes[1];
#endif
const ThemeDef& CurrentTheme() { return *g_theme; }
static float g_grad = -1;   // how far a custom colour fades to a lighter shade ("custom:<hue>:<0-100>"): 0 = flat, -1 = not set (DeskMode's own fade)
float ThemeGrad() { return g_grad; }
static ws g_themeId; ws ThemeIdNow() { return g_themeId; }   // the full id in use, fade included ("blue:40", "custom:200:40")
D2D1_COLOR_F ShiftColor(D2D1_COLOR_F c, float dh, float dl) {   // hue turned by dh degrees, lightness raised by dl
    float h, s, l; ToHsl(c.r, c.g, c.b, h, s, l); h = fmodf(h + dh + 360, 360); l = std::min(0.9f, l + dl);
    float q = l < .5f ? l * (1 + s) : l + s - l * s, p = 2 * l - q, x = h / 360;
    return D2D1_COLOR_F{Hue2(p, q, x + 1.f / 3), Hue2(p, q, x), Hue2(p, q, x - 1.f / 3), c.a};
}
D2D1_COLOR_F FadeEnd(const ThemeDef& t, D2D1_COLOR_F c, float g, float dl) {
    if (t.fadeHue < 0) return ShiftColor(c, -0.5f * g, dl * g);
    float h, s, l; ToHsl(c.r, c.g, c.b, h, s, l); float d = fmodf(t.fadeHue - h + 540, 360) - 180;   // the short way round the colour wheel; 100% lands on the chosen colour
    return ShiftColor(c, d * g / 100, dl * g);
}
static ThemeDef ParseTheme(const ws& id, float& grad);
void SetTheme(const ws& id) {
    static ThemeDef cur; cur = ParseTheme(id, g_grad); g_theme = &cur; g_themeId = id;
}
static ThemeDef g_dm; static float g_dmGrad = -1; static bool g_dmSet = false;
void SetDeskModeTheme(const ws& id) { if (id.empty()) { g_dmSet = false; return; } g_dm = ParseTheme(id, g_dmGrad); g_dmSet = true; }   // no colour of its own (no theme files yet): DeskMode wears the bar's, not the default
const ThemeDef& DeskModeTheme() { return g_dmSet ? g_dm : *g_theme; }
float DeskModeGrad() { return g_dmSet ? g_dmGrad : g_grad; }
static ThemeDef ParseTheme(const ws& given, float& g_grad) {
    const ws id = given.empty() ? ws(kDefaultTheme) : given;   // nothing chosen yet
    g_grad = -1;
    bool isCustom = id.size() > 7 && !_wcsnicmp(id.c_str(), L"custom:", 7);
    ws name = id; size_t cp = id.find(L':');   // a ready-made colour with a fade: "blue:40"
    if (!isCustom && cp != ws::npos) { name = id.substr(0, cp); g_grad = std::clamp((float)_wtof(id.c_str() + cp + 1), 0.f, 100.f); }
#ifdef PINK
    const ThemeDef* d = &kThemes[0];
#else
    const ThemeDef* d = &kThemes[1];
#endif
    for (int i = 0; i < kThemeCount; i++) if (EqI(kThemes[i].id, name)) d = &kThemes[i];
    static ThemeDef custom{L"custom", L"Custom", 0, false, 0};   // "custom:<hue>:<fade>:<sat>:<val>:<soft>:<fadeHue>": any colour (DeskDrawer and DeskTune ignore the last two); DeskDrawer and DeskTune read the same id
    custom.sat = custom.val = 1; custom.softness = 0; custom.fadeHue = -1;
    if (EqI(name, L"accent")) {   // Windows' accent colour (Settings > Personalisation > Colours), as DeskDrawer and DeskTune read it
        DWORD abgr = 0, n = sizeof abgr;
        if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\DWM", L"AccentColor", RRF_RT_REG_DWORD, nullptr, &abgr, &n) == 0) {
            float h, s, l; ToHsl((abgr & 255) / 255.f, ((abgr >> 8) & 255) / 255.f, ((abgr >> 16) & 255) / 255.f, h, s, l);
            if (s >= 0.1f) { custom = {L"accent", L"Windows accent", h, false, 0}; d = &custom; }
        }
    }
    if (isCustom) {
        custom.id = L"custom"; custom.name = L"Custom"; float p[6] = {0, 0, 100, 100, 0, -1}; int n = 0;
        for (const wchar_t* c = id.c_str() + 7; c && n < 6; c = wcschr(c, L':'), c = c ? c + 1 : c) p[n++] = (float)_wtof(c);
        if (n > 1) g_grad = std::clamp(p[1], 0.f, 100.f);
        custom.hue = fmodf(fmodf(p[0], 360) + 360, 360); custom.sat = std::clamp(p[2], 0.f, 100.f) / 100; custom.val = std::clamp(p[3], 0.f, 100.f) / 100;
        custom.softness = std::clamp(p[4], 0.f, 100.f) / 100; custom.fadeHue = p[5] < 0 ? -1.f : fmodf(p[5], 360); d = &custom;
    }
    if (EqI(d->id, L"dark") && g_grad < 0) g_grad = 54;   // the Dark colour comes with its fade
    return *d;
}
ThemeDef ThemeFromId(const ws& id, float& grad) { return ParseTheme(id, grad); }   // for the self-test: what an id means, without wearing it
D2D1_COLOR_F ColFor(const ThemeDef& t, uint32_t rgb, int a) {
    float r = ((rgb >> 16) & 255) / 255.f, g = ((rgb >> 8) & 255) / 255.f, b = (rgb & 255) / 255.f; float al = a / 255.f;
    if (t.kind > 0) {   // black / white / glass: the dark blues of the original become neutral; the light blues (accents) stay, darker on white
        float h, s, l; ToHsl(r, g, b, h, s, l); bool white = t.kind == 2, blue = h >= 185 && h <= 280 && s > 0.2f;
        auto grey = [&](float v) { r = g = b = v; };
        auto hsl = [&](float hh, float ss, float ll) { float q = ll < .5f ? ll * (1 + ss) : ll + ss - ll * ss, p = 2 * ll - q, x = hh / 360; r = Hue2(p, q, x + 1.f / 3); g = Hue2(p, q, x); b = Hue2(p, q, x - 1.f / 3); };
        if (white && rgb == 0xFFFFFF) grey(0x1B / 255.f);          // text and highlights: white -> near black
        else if (white && rgb == 0x000000) grey(1.f);              // text on accent fills: black -> white
        else if (white && t.hue >= 0 && ((blue && l < 0.5f) || (s < 0.1f && l < 0.2f))) hsl(t.hue, 1.f, 1 - l * 0.16f);   // Light: White's backgrounds (DeskMode's and Settings' near-black too) in very light blue
        else if (blue && l < 0.5f) { grey(white ? 1 - l * 0.3f : l * (t.kind == 3 ? 0.3f : 0.5f)); if (t.kind == 3) al *= 0.24f; }   // glass: mostly the blurred wallpaper (its colour shows through), a faint dark veil keeps white text readable   // backgrounds
        else if (blue && white) hsl(h, s, l * 0.72f);               // accents need contrast on a light bar
        else if (white && s < 0.1f && l < 0.35f) grey(1 - l);       // dark grey tooltips and menus
        return D2D1_COLOR_F{r, g, b, al};
    }
    if (t.hue >= 0) {
        float h, s, l; ToHsl(r, g, b, h, s, l);
        if (h >= 185 && h <= 280 && s > 0.2f) {   // only the blues move: greens, ambers and greys stay
            if (t.soft && l >= 0.5f) {   // the pink text and accents: on the line between the two pinks, the lighter blues near #FFCCF9, the deeper ones near #F61693
                float k = std::clamp((0.73f - l) / 0.15f, 0.f, 1.f);
                return D2D1_COLOR_F{(0xFF + (0xF6 - 0xFF) * k) / 255.f, (0xCC + (0x16 - 0xCC) * k) / 255.f, (0xF9 + (0x93 - 0xF9) * k) / 255.f, a / 255.f};
            }   // the pink text and accents: the accent 0x4CC2FF lands exactly on the user's orchid pink #F584F1
            else { h = t.hue + (h - 225) * 0.25f; if (t.soft) { s = std::min(s * 0.5f, 0.5f); l = l < 0.5f ? 0.52f + l * 0.22f : std::min(0.9f, l + 0.14f); } }
            if (h < 0) h += 360; if (h >= 360) h -= 360;
            s *= t.sat; if (l < 0.5f) l *= t.val;   // vividness for everything blue, brightness only for the dark backgrounds (accents keep their contrast)
            if (t.softness > 0 && l < 0.5f) { s *= 1 - 0.5f * t.softness; l += (0.5f + l * 0.2f - l) * t.softness; }   // softness: backgrounds go pastel, kept under mid-light so white text stays readable
            float q = l < .5f ? l * (1 + s) : l + s - l * s, p = 2 * l - q, hh = h / 360;
            r = Hue2(p, q, hh + 1.f / 3); g = Hue2(p, q, hh); b = Hue2(p, q, hh - 1.f / 3);
        }
    }
    return D2D1_COLOR_F{r, g, b, a / 255.f};
}
D2D1_COLOR_F Col(uint32_t rgb, int a) { return HighContrastOn() ? HighContrastCol(rgb, a) : ColFor(*g_theme, rgb, a); }   // high contrast: Windows' own colours (ui_access.cpp)
bool DuoTone(uint32_t rgb) {   // every theme fills its light accents in two tones (SolidB): Pink #FFCCF9 to #F61693, the others a light and a deep shade of their accent
    if (HighContrastOn()) return false;   // high contrast: one flat system colour
    float r = ((rgb >> 16) & 255) / 255.f, g = ((rgb >> 8) & 255) / 255.f, b = (rgb & 255) / 255.f, h, s, l; ToHsl(r, g, b, h, s, l);
    return h >= 185 && h <= 280 && s > 0.2f && l >= 0.5f;
}
