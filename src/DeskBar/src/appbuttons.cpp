#include "pch.h"
#include "app.h"
#include <shobjidl.h>

// The taskbar buttons' two extras: the app's recent files (right-click) and Win+1..9.
// Recent files come from Windows' own per-app list, the one its taskbar shows. Reading it can take half a second the first time, so a worker
// keeps a copy ready and the menu only ever looks at the copy: it opens at once and never changes after it is shown.
namespace {
struct Watched { ws aumid, exe; std::vector<AppDoc> docs; uint64_t stamp = ~0ull; };
std::mutex& g_mu = *new std::mutex;   // never destroyed: the worker can still be here while the process exits
std::map<ws, Watched>& g_watched = *new std::map<ws, Watched>;
HANDLE g_wake = nullptr;

bool Fixed(const ws& p) { return p.size() > 2 && p[1] == L':' && GetDriveTypeW(p.substr(0, 3).c_str()) == DRIVE_FIXED; }

// Changes whenever Windows writes any app's list (or the folder itself: a list cleared or removed).
uint64_t ListsStamp() {
    static const ws dir = KnownFolder(FOLDERID_Recent) + L"\\AutomaticDestinations"; uint64_t best = 0; WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileExW((dir + L"\\*").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0);
    if (h != INVALID_HANDLE_VALUE) { do best = std::max(best, ((uint64_t)fd.ftLastWriteTime.dwHighDateTime << 32) | fd.ftLastWriteTime.dwLowDateTime); while (FindNextFileW(h, &fd)); FindClose(h); }
    return best;
}
void Worker() {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    for (;;) {
        WaitForSingleObject(g_wake, 3000); uint64_t st = ListsStamp();
        std::vector<std::pair<ws, Watched>> todo;
        { std::lock_guard<std::mutex> l(g_mu); for (auto& [k, w] : g_watched) if (w.stamp != st) { w.stamp = st; todo.push_back({k, {w.aumid, w.exe}}); } }
        for (auto& [k, w] : todo) { auto docs = AppRecentRead(w.aumid, w.exe); std::lock_guard<std::mutex> l(g_mu); g_watched[k].docs = std::move(docs); }
    }
}
Watched& Slot(const ws& aumid, const ws& exe, bool now) {   // g_mu held
    if (!g_wake) { g_wake = CreateEventW(nullptr, FALSE, FALSE, nullptr); std::thread(Worker).detach(); }
    auto [it, added] = g_watched.try_emplace(Lower(aumid + L"|" + exe));
    if (added) { it->second.aumid = aumid; it->second.exe = exe; }
    if (added || now) { it->second.stamp = ~0ull; SetEvent(g_wake); }
    return it->second;
}
}

bool RecentTracking() {   // Settings > Personalisation > Start > "Show recently opened items"
    DWORD v = 1, n = sizeof v; RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", L"Start_TrackDocs", RRF_RT_REG_DWORD, nullptr, &v, &n); return v != 0;
}

// The id Windows gives an app that sets none: its path, with the system folders written as their GUIDs.
ws ImplicitAppId(const ws& exe) {
    if (exe.empty()) return {};
    const std::pair<const KNOWNFOLDERID*, const wchar_t*> roots[] = {
        {&FOLDERID_System, L"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"}, {&FOLDERID_SystemX86, L"{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}"},
        {&FOLDERID_ProgramFilesX86, L"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"}, {&FOLDERID_ProgramFiles, L"{6D809377-6AF0-444B-8957-A3773F02200E}"},
        {&FOLDERID_Windows, L"{F38BF404-1D43-42F2-9305-67DE0B28FC23}"}};
    for (auto& [id, guid] : roots) { ws r = KnownFolder(*id) + L"\\"; if (StartsI(exe, r)) return guid + (L"\\" + exe.substr(r.size())); }
    return exe;
}

// What a shortcut-style entry (Office's cloud documents) is called: the last part of its address.
ws RecentLinkName(const ws& args) {
    ws a = args; std::erase(a, L'"'); if (a.empty() || a.find(L"api.addins.") != ws::npos) return {};   // Office also lists its add-in templates: not files
    if (StartsI(a, L"http")) a = a.substr(0, a.find(L'?'));
    ws n = a.substr(a.find_last_of(L"\\/") + 1);
    if (StartsI(a, L"http") && !n.empty()) { wchar_t b[1024]; DWORD len = 1024; if (SUCCEEDED(UrlUnescapeW(n.data(), b, &len, URL_UNESCAPE_AS_UTF8))) n = b; }
    return n;
}

// Two rows with one name cannot be told apart: a short dim hint of the folder (and "online" for a cloud copy).
ws RecentPlace(ws where, bool online) {
    std::erase(where, L'"'); if (online) where = where.substr(0, where.find(L'?'));
    size_t e = where.find_last_of(L"\\/"); ws dir = e == ws::npos ? ws() : where.substr(0, e), folder = dir.substr(dir.find_last_of(L"\\/") + 1);
    if (online && !folder.empty()) folder = RecentLinkName(where.substr(0, e));
    auto cut = [](const ws& s, size_t head, size_t tail) { return s.size() > head + tail + 1 ? s.substr(0, head) + L"\x2026" + s.substr(s.size() - tail) : s; };
    return cut(folder, 5, 4) + (online ? L", online" : L"");
}

// What to run to open a file with this exe. A path ending in "\" (a drive's root) needs it doubled, or it escapes the closing quote.
ws RecentArgs(const ws& path) { return L"\"" + path + (path.ends_with(L'\\') ? L"\\\"" : L"\""); }

std::vector<AppDoc> AppRecentRead(const ws& aumid, const ws& exe) {   // blocking: from a worker
    std::vector<AppDoc> out; std::set<ws> seen;
    for (const ws& id : {aumid, ImplicitAppId(exe)}) {
        if (id.empty() || !out.empty()) continue;
        ComPtr<IApplicationDocumentLists> dl; if (FAILED(CoCreateInstance(CLSID_ApplicationDocumentLists, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&dl)))) break;
        ComPtr<IObjectArray> a; UINT n = 0; if (FAILED(dl->SetAppID(id.c_str())) || FAILED(dl->GetList(ADLT_RECENT, 16, IID_PPV_ARGS(&a))) || !a) continue;
        a->GetCount(&n);
        for (UINT i = 0; i < n && out.size() < 5; i++) {
            AppDoc d; ComPtr<IShellItem> si; ComPtr<IShellLinkW> sl;
            if (SUCCEEDED(a->GetAt(i, IID_PPV_ARGS(&si)))) {
                PWSTR p = nullptr; if (FAILED(si->GetDisplayName(SIGDN_FILESYSPATH, &p))) { if (FAILED(si->GetDisplayName(SIGDN_DESKTOPABSOLUTEPARSING, &p))) continue; }
                d.path = p; CoTaskMemFree(p);
                if (!(d.path.size() > 2 && d.path[1] == L':') && !StartsI(d.path, L"\\\\") && !StartsI(d.path, L"http")) continue;   // mail addresses, ms-photos: and the like are not files
                if (SUCCEEDED(si->GetDisplayName(SIGDN_NORMALDISPLAY, &p))) { d.name = p; CoTaskMemFree(p); }
                if (Fixed(d.path)) { DWORD at = GetFileAttributesW(d.path.c_str()); if (at == INVALID_FILE_ATTRIBUTES) continue; d.folder = at & FILE_ATTRIBUTE_DIRECTORY; }   // only local disks are looked at: a network or phone path can stall
            } else if (SUCCEEDED(a->GetAt(i, IID_PPV_ARGS(&sl)))) {
                wchar_t t[1024] = {}, ar[2048] = {}; sl->GetPath(t, 1024, nullptr, SLGP_RAWPATH); sl->GetArguments(ar, 2048);
                d.exe = ExpandEnv(t); d.args = ar; d.name = RecentLinkName(d.args); if (d.exe.empty() || d.name.empty()) continue;
            } else continue;
            if (d.name.empty()) d.name = FileNameOf(d.path);
            if (seen.insert(Lower(d.path + d.exe + d.args)).second) out.push_back(std::move(d));
        }
    }
    std::map<ws, int> same; for (auto& d : out) same[Lower(d.name)]++;
    for (auto& d : out) if (same[Lower(d.name)] > 1) d.hint = RecentPlace(d.path.empty() ? d.args : d.path, d.path.empty() && d.args.find(L"http") != ws::npos);
    return out;
}

void AppRecentWatch(const ws& aumid, const ws& exe, bool now) {
    if (aumid.empty() && exe.empty()) return;
    std::lock_guard<std::mutex> l(g_mu); Slot(aumid, exe, now);
}
std::vector<AppDoc> AppRecentFor(const ws& aumid, const ws& exe) {   // never blocks
    if ((aumid.empty() && exe.empty()) || !RecentTracking()) return {};
    std::lock_guard<std::mutex> l(g_mu); return Slot(aumid, exe, false).docs;
}

void AppRecentOpen(const AppDoc& d, const ws& aumid, const ws& exe) {
    if (!d.exe.empty()) { Launch(d.exe, d.args); return; }
    if (aumid.find(L'!') != ws::npos) {   // a Store app is handed the file through Windows
        ws id = aumid, path = d.path;
        std::thread([id, path] {
            CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
            ComPtr<IShellItem> si; ComPtr<IShellItemArray> arr; ComPtr<IApplicationActivationManager> m; DWORD pid = 0;
            HRESULT hr = SHCreateItemFromParsingName(path.c_str(), nullptr, IID_PPV_ARGS(&si));
            if (SUCCEEDED(hr)) hr = SHCreateShellItemArrayFromShellItem(si.Get(), IID_PPV_ARGS(&arr));
            if (SUCCEEDED(hr)) hr = CoCreateInstance(CLSID_ApplicationActivationManager, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&m));
            if (SUCCEEDED(hr)) { CoAllowSetForegroundWindow(m.Get(), nullptr); hr = m->ActivateForFile(id.c_str(), arr.Get(), L"open", &pid); }
            if (FAILED(hr)) { Log(L"recent file: the app would not take it (%08lx), opening it the usual way", hr); UiPost([path] { Launch(path); }); }
            CoUninitialize();
        }).detach();
        return;
    }
    if (exe.empty() || EqI(FileNameOf(exe), L"explorer.exe")) Launch(d.path); else Launch(exe, RecentArgs(d.path));
}

// ---- Win+1..9 ----
int NumKeyPin(UINT vk, bool winDown, bool ctrl, bool alt, bool on) { return on && winDown && vk >= '1' && vk <= '9' && !ctrl && !alt ? (int)(vk - '0') : 0; }
// As Windows' own taskbar: not running (or Shift) starts it; behind: comes forward; already in front: minimises, or the next of its windows.
PinDo PinKeyAction(int wins, bool inFront, bool shift) { return shift || !wins ? PinDo::Launch : !inFront ? PinDo::Focus : wins == 1 ? PinDo::Minimise : PinDo::Next; }

bool AppButtonsSelfTest(ws& detail) {
    int fails = 0; auto expect = [&](bool ok, const wchar_t* what) { if (!ok) { fails++; detail += ws(what) + L"; "; } };
    expect(NumKeyPin('1', true, false, false, true) == 1 && NumKeyPin('9', true, false, false, true) == 9 && !NumKeyPin('0', true, false, false, true) && !NumKeyPin('V', true, false, false, true)
           && !NumKeyPin('1', false, false, false, true) && !NumKeyPin('1', true, true, false, true) && !NumKeyPin('1', true, false, true, true) && !NumKeyPin('1', true, false, false, false), L"Win+1..9 and only those");
    expect(PinKeyAction(0, false, false) == PinDo::Launch && PinKeyAction(1, false, false) == PinDo::Focus && PinKeyAction(1, true, false) == PinDo::Minimise
           && PinKeyAction(3, false, false) == PinDo::Focus && PinKeyAction(3, true, false) == PinDo::Next && PinKeyAction(3, true, true) == PinDo::Launch, L"what each press does");
    ws sys = KnownFolder(FOLDERID_System), pf = KnownFolder(FOLDERID_ProgramFiles);
    expect(ImplicitAppId(sys + L"\\a.exe") == L"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\a.exe" && ImplicitAppId(pf + L"\\x\\b.exe") == L"{6D809377-6AF0-444B-8957-A3773F02200E}\\x\\b.exe"
           && ImplicitAppId(L"Z:\\c.exe") == L"Z:\\c.exe", L"the id of an app without one");
    expect(RecentLinkName(L"https://d.docs.live.net/1/Desktop/My%20file.docx") == L"My file.docx" && RecentLinkName(L"\"C:\\x\\y.txt\"") == L"y.txt"
           && RecentLinkName(L"https://api.addins.store.office.com/t/a.xlsx?x=1").empty() && RecentLinkName(L"").empty(), L"names of cloud documents");
    expect(RecentPlace(L"C:\\x\\Work\\a.docx", false) == L"Work" && RecentPlace(L"https://h/p/My%20Docs/a.docx?w=1", true) == L"My Docs, online"
           && RecentPlace(L"C:\\Demetriou_UC1381123\\f", false) == L"Demet\x2026" L"1123", L"same names get their folder");
    expect(RecentLinkName(L"https://h/%CE%95.txt") == L"\x0395.txt" && RecentArgs(L"C:\\a b\\c.txt") == L"\"C:\\a b\\c.txt\"" && RecentArgs(L"D:\\") == L"\"D:\\\\\"", L"Greek names and what an app is handed");
    expect(AppRecentRead(L"DeskBar.SelfTest.NoSuchApp", L"").empty(), L"an unknown app has no list");
    // the menu only reads the ready copy
    AppRecentWatch(L"Microsoft.Windows.Explorer", L"", false); Sleep(1500);
    auto t0 = std::chrono::steady_clock::now(); auto docs = AppRecentFor(L"Microsoft.Windows.Explorer", L"");
    double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    expect(ms < 20 && docs.size() <= 5, L"asking is instant");
    detail += Fmt(L"Explorer has %d recent, asked in %.2f ms", (int)docs.size(), ms);
    return !fails;
}
