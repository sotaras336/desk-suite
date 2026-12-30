#include "pch.h"
#include "app.h"
#include <set>

// DeskTune's "Warn when an app adds itself to startup". DeskTune isn't running between sign-ins, so the bar, which is, watches the places
// and asks DeskTune to look when a new name shows up. DeskTune decides what to say. Only while the warning is on (its known-startup.txt is there).
// Scheduled tasks can't be watched without administrator rights: DeskTune finds those at the next sign-in.
namespace {
const wchar_t* const kRun = L"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
const wchar_t* const kApps = L"Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\CurrentVersion\\AppModel\\SystemAppData";
const wchar_t* const kServices = L"SYSTEM\\CurrentControlSet\\Services";

std::vector<ws> Subkeys(HKEY k) {
    std::vector<ws> out; wchar_t name[256];
    for (DWORD i = 0, n = 256; RegEnumKeyExW(k, i, name, &n, nullptr, nullptr, nullptr, nullptr) == ERROR_SUCCESS; i++, n = 256) out.push_back(name);
    return out;
}
bool Number(HKEY k, const wchar_t* sub, const wchar_t* value, DWORD want) {
    DWORD v = 0, n = sizeof v; return RegGetValueW(k, sub, value, RRF_RT_REG_DWORD, nullptr, &v, &n) == ERROR_SUCCESS && v == want;
}
void Values(HKEY root, REGSAM view, std::set<ws>& out) {
    HKEY k; if (RegOpenKeyExW(root, kRun, 0, KEY_QUERY_VALUE | view, &k) != ERROR_SUCCESS) return;
    wchar_t name[512];
    for (DWORD i = 0, n = 512; RegEnumValueW(k, i, name, &n, nullptr, nullptr, nullptr, nullptr) == ERROR_SUCCESS; i++, n = 512) out.insert(Fmt(L"run %p %lu ", (void*)root, view) + name);
    RegCloseKey(k);
}
// Everything that starts by itself, by name only.
std::set<ws> Names() {
    std::set<ws> out;
    Values(HKEY_CURRENT_USER, 0, out); Values(HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY, out); Values(HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, out);
    for (auto id : {&FOLDERID_Startup, &FOLDERID_CommonStartup}) {
        WIN32_FIND_DATAW f; HANDLE h = FindFirstFileW((KnownFolder(*id) + L"\\*").c_str(), &f); if (h == INVALID_HANDLE_VALUE) continue;
        do { if (!(f.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !EqI(f.cFileName, L"desktop.ini")) out.insert(ws(L"file ") + f.cFileName); } while (FindNextFileW(h, &f));
        FindClose(h);
    }
    HKEY apps;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kApps, 0, KEY_READ, &apps) == ERROR_SUCCESS) {   // Store apps: a startup task that is switched on (State 2)
        for (auto& pkg : Subkeys(apps)) {
            HKEY pk; if (RegOpenKeyExW(apps, pkg.c_str(), 0, KEY_READ, &pk) != ERROR_SUCCESS) continue;
            for (auto& task : Subkeys(pk)) if (Number(pk, task.c_str(), L"State", 2)) out.insert(L"app " + pkg + L" " + task);
            RegCloseKey(pk);
        }
        RegCloseKey(apps);
    }
    HKEY services;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, kServices, 0, KEY_READ, &services) == ERROR_SUCCESS) {   // services set to start with Windows
        for (auto& s : Subkeys(services)) if (Number(services, s.c_str(), L"Start", 2)) out.insert(L"service " + s);
        RegCloseKey(services);
    }
    return out;
}

void WatchStartup() {
    struct Key { HKEY key; BOOL tree; HANDLE ev; };
    std::vector<Key> keys; std::vector<HANDLE> waits;
    auto arm = [](const Key& k) { RegNotifyChangeKeyValue(k.key, k.tree, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET, k.ev, TRUE); };
    auto add = [&](HKEY root, const wchar_t* path, REGSAM view, BOOL tree) {
        Key k{nullptr, tree, nullptr}; if (RegOpenKeyExW(root, path, 0, KEY_NOTIFY | view, &k.key) != ERROR_SUCCESS) return;
        k.ev = CreateEventW(nullptr, FALSE, FALSE, nullptr); arm(k); keys.push_back(k); waits.push_back(k.ev);
    };
    add(HKEY_CURRENT_USER, kRun, 0, FALSE); add(HKEY_LOCAL_MACHINE, kRun, KEY_WOW64_64KEY, FALSE); add(HKEY_LOCAL_MACHINE, kRun, KEY_WOW64_32KEY, FALSE);
    add(HKEY_CURRENT_USER, kApps, 0, TRUE); add(HKEY_LOCAL_MACHINE, kServices, 0, FALSE);
    for (auto id : {&FOLDERID_Startup, &FOLDERID_CommonStartup}) {
        HANDLE h = FindFirstChangeNotificationW(KnownFolder(*id).c_str(), FALSE, FILE_NOTIFY_CHANGE_FILE_NAME);
        if (h != INVALID_HANDLE_VALUE) waits.push_back(h);
    }
    if (waits.empty()) return;
    std::set<ws> seen = Names(); ULONGLONG due = 0;
    for (;;) {
        ULONGLONG now = GetTickCount64();
        DWORD r = WaitForMultipleObjects((DWORD)waits.size(), waits.data(), FALSE, !due ? INFINITE : due > now ? (DWORD)(due - now) : 0);
        if (r < WAIT_OBJECT_0 + waits.size()) {
            size_t i = r - WAIT_OBJECT_0;
            if (i < keys.size()) arm(keys[i]); else FindNextChangeNotification(waits[i]);
            if (!due) due = GetTickCount64() + 5000;   // let the installer finish; not pushed back, so a busy key can't put it off for ever
            continue;
        }
        if (r != WAIT_TIMEOUT) return;
        due = 0;
        if (!FileExists(KnownFolder(FOLDERID_LocalAppData) + L"\\DeskTune\\known-startup.txt")) continue;
        bool fresh = false; for (auto& n : Names()) fresh |= seen.insert(n).second;
        if (!fresh) continue;
        ws exe = DeskAppExe(L"DeskTune"); if (!FileExists(exe)) continue;
        Log(L"startup: something new starts with Windows, asking DeskTune to look");
        UiPost([exe] { Launch(exe, L"--check now"); });
    }
}
}  // namespace

void StartupWatchStart() { std::thread(WatchStartup).detach(); }
