#include "pch.h"
#include "search.h"
#include <dbt.h>
#include <condition_variable>
#include <functional>
#include <thread>

// An index of EVERY file and folder name on the fixed and removable drives (hidden, system, Windows, Program Files, AppData: all of it; only the
// Recycle Bin and System Volume Information are left out), searched in tens of milliseconds. A scan runs in its own background-priority process
// (DeskBar.exe --buildindex) and writes fileindex.<time>.bin; the bar maps that file read-only and never copies it, so a few million names cost
// almost no private memory and "loading" is instant. Two name lists live in the file: a FOLDED one (lower case, accents and final sigma removed:
// "Εργασία" matches "εργασια") that searches run over, and the ORIGINAL one that full paths are rebuilt from for the results shown.
namespace {
constexpr uint32_t kRoot = 0x80000000u;

// ---------------------------------------------------------------- folding
// What both the names in the index and what you type go through, so they meet in the middle.
std::string FoldName(const wchar_t* s, size_t n) {
    bool ascii = true; for (size_t i = 0; i < n; i++) if (s[i] >= 0x80) { ascii = false; break; }
    if (ascii) { std::string o(n, 0); for (size_t i = 0; i < n; i++) { char c = (char)s[i]; o[i] = c >= 'A' && c <= 'Z' ? (char)(c + 32) : c; } return o; }
    ws w(s, n); int m = NormalizeString(NormalizationKD, w.c_str(), (int)w.size(), nullptr, 0); ws d(m > 0 ? m : 0, 0);
    if (m > 0) m = NormalizeString(NormalizationKD, w.c_str(), (int)w.size(), d.data(), m); if (m <= 0) d = w; else d.resize(m);
    ws r; r.reserve(d.size());
    for (wchar_t c : d) { WORD t = 0; GetStringTypeW(CT_CTYPE3, &c, 1, &t); if (!(t & C3_NONSPACING)) r += c; }   // accents, Greek tonos
    if (!r.empty()) CharLowerBuffW(r.data(), (DWORD)r.size());
    for (auto& c : r) if (c == 0x3C2) c = 0x3C3;   // final sigma
    return Narrow(r);
}

// ---------------------------------------------------------------- the file
#pragma pack(push, 1)
struct Hdr { char magic[8]; uint32_t version, count, rootCount, pad; uint64_t lowBytes, origBytes, rootBytes, fileBytes; };
#pragma pack(pop)
constexpr char kMagic[8] = {'D', 'B', '3', 'I', 'D', 'X', '2', 0};

// What a scan collects. Entry i has a folded name (arena `low`, offsets noff), an original name (arena `orig`, offsets ooff), a parent (an entry
// index, or kRoot | n for the n-th scan root) and a folder flag. A folder is always added before what is inside it. Names end with '\n'.
struct Builder {
    std::string low, orig; std::vector<uint32_t> noff, ooff, parent; std::vector<uint8_t> dir; std::vector<std::string> roots;
    size_t Count() const { return dir.size(); }
    uint32_t AddRoot(ws path) { while (path.size() > 3 && path.back() == L'\\') path.pop_back(); if (path.size() == 3 && path[1] == L':') path.pop_back(); roots.push_back(Narrow(path)); return kRoot | (uint32_t)(roots.size() - 1); }   // "C:\" -> "C:"
    uint32_t Add(uint32_t par, const wchar_t* name, bool d) {
        uint32_t me = (uint32_t)dir.size(); size_t n = wcslen(name);
        noff.push_back((uint32_t)low.size()); ooff.push_back((uint32_t)orig.size());
        low += FoldName(name, n); low += '\n'; orig += Narrow(ws(name, n)); orig += '\n'; parent.push_back(par); dir.push_back(d ? 1 : 0); return me;
    }
    bool Full() const { return low.size() > 0xE0000000u || orig.size() > 0xE0000000u || dir.size() > 0x7FFFFFF0u; }   // offsets are 32-bit
};

bool WriteIndex(const ws& path, const Builder& b) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr); if (h == INVALID_HANDLE_VALUE) return false;
    uint32_t c = (uint32_t)b.Count(); std::string rootBlob; for (auto& r : b.roots) { rootBlob += r; rootBlob += '\0'; }
    Hdr hd{}; memcpy(hd.magic, kMagic, 8); hd.version = 2; hd.count = c; hd.rootCount = (uint32_t)b.roots.size(); hd.lowBytes = b.low.size(); hd.origBytes = b.orig.size(); hd.rootBytes = rootBlob.size();
    hd.fileBytes = sizeof(Hdr) + 4ull * (c + 1) * 2 + 4ull * c + c + hd.lowBytes + hd.origBytes + hd.rootBytes;
    bool ok = true; auto put = [&](const void* p, size_t n) { const char* q = (const char*)p; while (ok && n) { DWORD w = 0, k = (DWORD)std::min<size_t>(n, 1u << 24); ok = WriteFile(h, q, k, &w, nullptr) && w == k; q += k; n -= k; } };
    uint32_t endLow = (uint32_t)b.low.size(), endOrig = (uint32_t)b.orig.size();
    put(&hd, sizeof hd); put(b.noff.data(), 4ull * c); put(&endLow, 4); put(b.ooff.data(), 4ull * c); put(&endOrig, 4);
    put(b.parent.data(), 4ull * c); put(b.dir.data(), c); put(b.low.data(), b.low.size()); put(b.orig.data(), b.orig.size()); put(rootBlob.data(), rootBlob.size());
    ok = CloseHandle(h) && ok; return ok;
}

// A saved index, mapped. Open() proves every offset is inside the file before anything reads it (the first compressed index read past its
// end and crashed the bar after every scan): after that, no lookup can leave the mapping.
struct Index {
    HANDLE file = INVALID_HANDLE_VALUE, map = nullptr; const uint8_t* base = nullptr; uint64_t bytes = 0;
    uint32_t count = 0; const uint32_t *noff = nullptr, *ooff = nullptr, *parent = nullptr; const uint8_t* dir = nullptr; const char *low = nullptr, *orig = nullptr; uint64_t lowBytes = 0;
    std::vector<std::string_view> roots;
    Index() = default; Index(const Index&) = delete; Index& operator=(const Index&) = delete;
    ~Index() { if (base) UnmapViewOfFile(base); if (map) CloseHandle(map); if (file != INVALID_HANDLE_VALUE) CloseHandle(file); }
    bool Open(const ws& path, bool checkedBefore = false) {
        file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr); if (file == INVALID_HANDLE_VALUE) return false;
        LARGE_INTEGER sz; if (!GetFileSizeEx(file, &sz) || sz.QuadPart < (LONGLONG)sizeof(Hdr)) return false; bytes = (uint64_t)sz.QuadPart;
        map = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr); if (!map) return false;
        base = (const uint8_t*)MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0); if (!base) return false;
        const Hdr* h = (const Hdr*)base; if (memcmp(h->magic, kMagic, 8) != 0 || h->version != 2 || h->count == 0 || h->count > 0x7FFFFFF0u || h->lowBytes == 0 || h->origBytes == 0) return false;
        uint64_t c = h->count, oN = sizeof(Hdr), oO = oN + 4 * (c + 1), oP = oO + 4 * (c + 1), oD = oP + 4 * c, oL = oD + c, oR = oL + h->lowBytes + h->origBytes, end = oR + h->rootBytes;
        if (end != bytes || h->fileBytes != bytes || h->lowBytes > 0xFFFFFFFFull || h->origBytes > 0xFFFFFFFFull) return false;
        count = h->count; noff = (const uint32_t*)(base + oN); ooff = (const uint32_t*)(base + oO); parent = (const uint32_t*)(base + oP); dir = base + oD;
        low = (const char*)(base + oL); orig = low + h->lowBytes; lowBytes = h->lowBytes;
        if (noff[0] != 0 || noff[count] != h->lowBytes || ooff[0] != 0 || ooff[count] != h->origBytes || low[h->lowBytes - 1] != '\n' || orig[h->origBytes - 1] != '\n') return false;
        if (!checkedBefore) for (uint32_t i = 0; i < count; i++) {   // names grow, parents come first (a saved list never changes: once per file is enough)
            if (noff[i + 1] <= noff[i] || noff[i + 1] > h->lowBytes || ooff[i + 1] <= ooff[i] || ooff[i + 1] > h->origBytes) return false;
            uint32_t p = parent[i]; if (p & kRoot) { if ((p & ~kRoot) >= h->rootCount) return false; } else if (p >= i) return false;
        }
        const char* r = (const char*)(base + oR); const char* re = r + h->rootBytes;
        for (uint32_t i = 0; i < h->rootCount; i++) { const char* z = (const char*)memchr(r, 0, re - r); if (!z) return false; roots.emplace_back(r, z - r); r = z + 1; }
        return r == re;
    }
    std::string_view Folded(size_t i) const { return {low + noff[i], noff[i + 1] - noff[i] - 1}; }
    std::string_view Name(size_t i) const { return {orig + ooff[i], ooff[i + 1] - ooff[i] - 1}; }
    std::string Path(size_t i) const {
        std::vector<uint32_t> chain; uint32_t p = (uint32_t)i;
        for (;;) { chain.push_back(p); uint32_t q = parent[p]; if (q & kRoot) { std::string out(roots[q & ~kRoot]); for (auto it = chain.rbegin(); it != chain.rend(); ++it) { out += '\\'; out.append(Name(*it)); } return out; } p = q; }
    }
    int Depth(size_t i) const { int n = 1; uint32_t p = parent[i]; while (!(p & kRoot)) { n++; p = parent[p]; } for (char c : roots[p & ~kRoot]) n += c == '\\'; return n; }
};

// The list is mapped only while you search: walking 2-3 million names pulls ~90 MB of it into the bar's memory, and Windows kept it there for hours after one
// search. Start maps it as it opens (FileIndexWarm), a search maps it if needed (Acquire), and three idle minutes later it is let go (FileIndexStart's timer).
std::shared_ptr<const Index> g_ix; std::mutex g_mu, g_loadMu; std::atomic<uint64_t> g_lastUse{0}; ws g_checked;   // g_checked: the file whose offsets were proven sound
constexpr uint64_t kIdleMs = 3 * 60000;
std::atomic<uint64_t> g_scanStart{0}; void FreshPrune();   // when the last finished scan started, and the new files it now covers (below)
ws IndexDir() { return DirOf(DataPath(L"fileindex.x")); }
std::vector<ws> IndexFiles() {   // newest first (the name carries the time, fixed width)
    std::vector<ws> v; WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileExW((IndexDir() + L"\\fileindex.*.bin").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0);
    if (h != INVALID_HANDLE_VALUE) { do v.push_back(fd.cFileName); while (FindNextFileW(h, &fd)); FindClose(h); }
    std::sort(v.begin(), v.end(), [](const ws& a, const ws& b) { return a > b; }); return v;
}
void TidyOld(const ws& keep) {   // older generations, the temp files of an interrupted scan, the text index of the old format
    for (auto& f : IndexFiles()) if (f != keep) DeleteFileW((IndexDir() + L"\\" + f).c_str());
    WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileExW((IndexDir() + L"\\fileindex.*.tmp").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0);
    if (h != INVALID_HANDLE_VALUE) { do DeleteFileW((IndexDir() + L"\\" + fd.cFileName).c_str()); while (FindNextFileW(h, &fd)); FindClose(h); }
    DeleteFileW(DataPath(L"fileindex.txt").c_str());
}
void LoadNewest() {
    std::lock_guard<std::mutex> one(g_loadMu);
    for (auto& f : IndexFiles()) {
        auto ix = std::make_shared<Index>(); uint64_t t = Now(); bool known; { std::lock_guard<std::mutex> l(g_mu); known = g_checked == f; }
        if (!ix->Open(IndexDir() + L"\\" + f, known)) { Log(L"file index: %s is not usable, trying the next", f.c_str()); continue; }
        size_t n = ix->count; uint64_t mb = ix->bytes >> 20; { std::lock_guard<std::mutex> l(g_mu); g_ix = ix; g_checked = f; }
        g_lastUse = Now(); if (!known) { Log(L"file index: %d entries mapped from %s (%d MB, %d ms)", (int)n, f.c_str(), (int)mb, (int)(Now() - t)); TidyOld(f); }
        return;
    }
}
std::shared_ptr<const Index> Acquire() {   // the mapped list, mapping it first if it was let go (any thread but the UI's: a cold disk can take a moment)
    { std::lock_guard<std::mutex> l(g_mu); if (g_ix) { g_lastUse = Now(); return g_ix; } }
    LoadNewest(); std::lock_guard<std::mutex> l(g_mu); g_lastUse = Now(); return g_ix;
}
void DropIfIdle(uint64_t idleMs) {   // a search still running keeps its own reference, so the map goes when it is done
    std::shared_ptr<const Index> gone; { std::lock_guard<std::mutex> l(g_mu); if (!g_ix || Now() - g_lastUse < idleMs) return; gone = std::move(g_ix); }
}

// ---------------------------------------------------------------- the scan
bool IsCloudRoot(const ws& root) {
    wchar_t r[4] = {root[0], L':', L'\\', 0}; wchar_t label[128] = {}; if (!GetVolumeInformationW(r, label, 128, nullptr, nullptr, nullptr, nullptr, 0)) return false;
    return ContainsI(label, L"Google Drive") || ContainsI(label, L"OneDrive");
}
std::vector<ws> Roots() {   // whole drives: fixed disks and USB sticks that are plugged in (not network shares, not empty card readers)
    std::vector<ws> v; wchar_t drives[256]; GetLogicalDriveStringsW(256, drives);
    for (wchar_t* d = drives; *d; d += wcslen(d) + 1) {
        UINT t = GetDriveTypeW(d); if (t != DRIVE_FIXED && t != DRIVE_REMOVABLE) continue;
        if (!GetVolumeInformationW(d, nullptr, 0, nullptr, nullptr, nullptr, nullptr, 0)) continue;   // no disk in it
        v.push_back(d);
    }
    return v;
}
bool NeverIndexed(const wchar_t* n) { return !_wcsicmp(n, L"$Recycle.Bin") || !_wcsicmp(n, L"System Volume Information"); }   // Windows' own bookkeeping: nobody looks for files there, and it is locked anyway
void Walk(const ws& root, uint64_t budgetMs, Builder& out, size_t cap) {
    struct Dir { ws path; uint32_t id; int depth; };
    std::vector<Dir> stack; stack.push_back({root, out.AddRoot(root), 0}); uint64_t t0 = Now(); unsigned tick = 0;
    while (!stack.empty()) {
        Dir d = std::move(stack.back()); stack.pop_back(); bool bs = d.path.back() == L'\\';
        WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileExW((d.path + (bs ? L"*" : L"\\*")).c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
        if (h == INVALID_HANDLE_VALUE) continue;
        do {
            if (fd.cFileName[0] == L'.' && (!fd.cFileName[1] || (fd.cFileName[1] == L'.' && !fd.cFileName[2]))) continue;
            bool isDir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (isDir && NeverIndexed(fd.cFileName)) continue;
            uint32_t id = out.Add(d.id, fd.cFileName, isDir);
            if (isDir) {
                bool follow = d.depth < 120;
                if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) { DWORD tag = fd.dwReserved0; if (tag == IO_REPARSE_TAG_SYMLINK || tag == IO_REPARSE_TAG_MOUNT_POINT) follow = false; }   // links loop and list things twice; cloud folders are fine
                if (follow) stack.push_back({d.path + (bs ? L"" : L"\\") + fd.cFileName, id, d.depth + 1});
            }
            if (out.Count() > cap || out.Full() || ((++tick & 0x3F) == 0 && Now() - t0 > budgetMs)) { FindClose(h); return; }   // never let one huge place hold everything up
        } while (FindNextFileW(h, &fd));
        FindClose(h);
    }
}
ws NewGenerationName() { FILETIME f; GetSystemTimeAsFileTime(&f); return Fmt(L"fileindex.%08lx%08lx.bin", f.dwHighDateTime, f.dwLowDateTime); }
// The scan: "DeskBar.exe --buildindex", started by SpawnScan, in its own process at background priority for CPU, disk and memory. Inside the bar it
// competed with the window thread for the heap lock, and a crash in it took the bar down with it.
int FileIndexBuildMain() {
    SetPriorityClass(GetCurrentProcess(), PROCESS_MODE_BACKGROUND_BEGIN);
    uint64_t t0 = Now(); Builder b; std::vector<ws> cloud, normal; for (auto& r : Roots()) (IsCloudRoot(r) ? cloud : normal).push_back(r);
    auto run = [&](const ws& r, bool c) { size_t before = b.Count(); uint64_t t = Now(); Walk(r, c ? 5 * 60000 : 20 * 60000, b, 40000000); Log(L"file index root %s: %d entries, %d ms", r.c_str(), (int)(b.Count() - before), (int)(Now() - t)); };
    for (auto& r : normal) run(r, false);
    for (auto& r : cloud) run(r, true);
    Log(L"file index: %d entries in %d ms", (int)b.Count(), (int)(Now() - t0));
    if (b.Count() == 0) return 2;
    ws name = NewGenerationName(), tmp = IndexDir() + L"\\" + name + L".tmp", fin = IndexDir() + L"\\" + name;
    if (!WriteIndex(tmp, b)) { DeleteFileW(tmp.c_str()); Log(L"file index: could not write %s (%lu)", tmp.c_str(), GetLastError()); return 3; }
    if (!MoveFileExW(tmp.c_str(), fin.c_str(), MOVEFILE_REPLACE_EXISTING)) { DeleteFileW(tmp.c_str()); return 4; }
    return 0;
}
void SpawnScan() {
    static std::atomic<bool> running{false}; if (running.exchange(true)) return;
    uint64_t started = Now();
    std::thread([started] {
        wchar_t exe[MAX_PATH]; GetModuleFileNameW(nullptr, exe, MAX_PATH); ws cmd = L"\"" + ws(exe) + L"\" --buildindex";
        STARTUPINFOW si{sizeof si}; PROCESS_INFORMATION pi{}; DWORD code = (DWORD)-1;
        if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS, nullptr, nullptr, &si, &pi)) {
            if (WaitForSingleObject(pi.hProcess, 40 * 60 * 1000) == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code); else TerminateProcess(pi.hProcess, 1);   // our own child, by handle
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        } else Log(L"file index: could not start the scan (%lu)", GetLastError());
        if (code == 0) { LoadNewest(); g_scanStart = started; FreshPrune(); } else Log(L"file index: the scan ended with %lu, keeping the old list", code);
        running = false;
    }).detach();
}

// ---------------------------------------------------------------- what is new since the last scan
// The full scan runs every few hours, so a file you saved a minute ago was not in the list and search could not find it. Windows tells us about every
// file created or renamed on every drive, and those names are kept here (and saved, so a restart of the bar keeps them) until a scan that started after
// them has them too. Only names that APPEAR are kept: something deleted or moved away is dropped by the existence check every result goes through anyway.
struct Fresh { ws path; std::string name, dirs; bool dir; uint64_t t; };   // name and dirs folded, as the index has them
std::vector<Fresh> g_fresh; std::mutex g_fmu; bool g_freshDirty = false; std::atomic<bool> g_freshLoading{false};   // the saved list is still being read
constexpr size_t kFreshMax = 20000;
bool FreshSkip(const ws& p) {   // churn nobody searches for: app data, temp and build output (the index has them all anyway, from the next scan)
    ws l = Lower(p);
    for (const wchar_t* s : {L"\\appdata\\", L"\\$recycle.bin", L"\\system volume information", L"\\node_modules\\", L"\\.git\\", L"\\__pycache__\\", L"\\windows\\", L"\\programdata\\", L"\\program files"})
        if (l.find(s) != ws::npos) return true;
    ws n = FileNameOf(l); return n.empty() || n[0] == L'~' || n.ends_with(L".tmp") || n.ends_with(L".crdownload") || n.ends_with(L".part") || n.ends_with(L".partial");
}
static Fresh MakeFresh(const ws& path, bool dir, uint64_t t) {
    ws n = FileNameOf(path), d = DirOf(path); return {path, FoldName(n.c_str(), n.size()), FoldName(d.c_str(), d.size()), dir, t};
}
void FreshKeep(const ws& path, bool dir, uint64_t t) {
    Fresh f = MakeFresh(path, dir, t);
    std::lock_guard<std::mutex> l(g_fmu);
    std::erase_if(g_fresh, [&](const Fresh& x) { return EqI(x.path, path); });
    g_fresh.push_back(std::move(f)); if (g_fresh.size() > kFreshMax) g_fresh.erase(g_fresh.begin(), g_fresh.begin() + 5000);   // a huge unzip: keep the newest
    g_freshDirty = true;
}
bool IsLink(const ws& path) {   // links loop and list things twice; cloud folders are reparse points too, and fine
    WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileExW(path.c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0); if (h == INVALID_HANDLE_VALUE) return true; FindClose(h);
    return (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && (fd.dwReserved0 == IO_REPARSE_TAG_SYMLINK || fd.dwReserved0 == IO_REPARSE_TAG_MOUNT_POINT);
}
// A folder that is moved or renamed into place is announced alone, never what is inside it: that is read here.
void FreshAdd(const ws& path) {
    if (FreshSkip(path)) return;
    DWORD a = GetFileAttributesW(path.c_str()); if (a == INVALID_FILE_ATTRIBUTES) return;
    FreshKeep(path, (a & FILE_ATTRIBUTE_DIRECTORY) != 0, Now());
    if (!(a & FILE_ATTRIBUTE_DIRECTORY) || IsLink(path)) return;
    std::vector<ws> stack{path}; int left = 5000;   // shortcut: a bigger folder moved in is complete only after the next scan
    while (!stack.empty() && left > 0) {
        ws dir = std::move(stack.back()); stack.pop_back(); WIN32_FIND_DATAW fd;
        HANDLE h = FindFirstFileExW((dir + L"\\*").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH); if (h == INVALID_HANDLE_VALUE) continue;
        do {
            if (!wcscmp(fd.cFileName, L".") || !wcscmp(fd.cFileName, L"..")) continue;
            ws p = dir + L"\\" + fd.cFileName; if (FreshSkip(p)) continue;
            bool d = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0; FreshKeep(p, d, Now()); left--;
            bool link = (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && (fd.dwReserved0 == IO_REPARSE_TAG_SYMLINK || fd.dwReserved0 == IO_REPARSE_TAG_MOUNT_POINT);   // links loop
            if (d && !link) stack.push_back(p);
        } while (left > 0 && FindNextFileW(h, &fd));
        FindClose(h);
    }
}
ws FreshFile() { return DataPath(L"freshfiles.txt"); }
void FreshSave() {   // one path per line; only when something changed
    if (g_freshLoading) return;   // not while the saved list is still being read: the file would be cut down to what arrived meanwhile
    std::string out; { std::lock_guard<std::mutex> l(g_fmu); if (!g_freshDirty) return; g_freshDirty = false; for (auto& f : g_fresh) out += Narrow(f.path) + "\n"; }
    WriteAtomic(FreshFile(), out);
}
// What was new when the bar last ran; time 0, so the first scan that finishes takes over. Windows is asked about every path, which takes seconds for a
// long list, so this runs off the screen thread: it is read off to the side and put in with one step, under whatever the watchers added meanwhile.
void FreshLoad() {
    std::string in; std::vector<Fresh> old; std::unordered_set<ws> seen;
    if (ReadAll(FreshFile(), in)) for (size_t a = 0, b; (b = in.find('\n', a)) != std::string::npos; a = b + 1) {
        ws p = Widen(in.substr(a, b - a)); DWORD at = p.empty() ? INVALID_FILE_ATTRIBUTES : GetFileAttributesW(p.c_str());
        if (at != INVALID_FILE_ATTRIBUTES && seen.insert(Lower(p)).second) old.push_back(MakeFresh(p, (at & FILE_ATTRIBUTE_DIRECTORY) != 0, 0));
    }
    std::lock_guard<std::mutex> l(g_fmu);
    seen.clear(); for (auto& f : g_fresh) seen.insert(Lower(f.path));
    std::erase_if(old, [&](const Fresh& f) { return seen.contains(Lower(f.path)); });
    old.insert(old.end(), std::make_move_iterator(g_fresh.begin()), std::make_move_iterator(g_fresh.end()));
    if (old.size() > kFreshMax) old.erase(old.begin(), old.end() - kFreshMax);
    g_fresh = std::move(old); if (!g_fresh.empty()) g_freshDirty = true; g_freshLoading = false;
}
HANDLE OpenWatch(const ws& root) {
    HANDLE h = CreateFileW(root.c_str(), FILE_LIST_DIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, nullptr);
    if (h == INVALID_HANDLE_VALUE) Log(L"file index: can't watch %s (%lu)", root.c_str(), GetLastError());
    return h;
}
void WatchLoop(ws root, HANDLE h, HANDLE stop) {   // until the drive fails or `stop` is set; closes h
    std::vector<BYTE> buf(64 * 1024); if (root.back() != L'\\') root += L'\\';
    OVERLAPPED o{}; o.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr); HANDLE wait[2] = {o.hEvent, stop};
    for (;;) {
        DWORD got = 0;
        if (!ReadDirectoryChangesW(h, buf.data(), (DWORD)buf.size(), TRUE, FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME, nullptr, &o, nullptr)) { Log(L"file index: stopped watching %s (%lu)", root.c_str(), GetLastError()); break; }
        if (WaitForMultipleObjects(stop ? 2 : 1, wait, FALSE, INFINITE) != WAIT_OBJECT_0) { CancelIo(h); GetOverlappedResult(h, &o, &got, TRUE); break; }
        if (!GetOverlappedResult(h, &o, &got, FALSE)) { Log(L"file index: stopped watching %s (%lu)", root.c_str(), GetLastError()); break; }
        if (!got) { Log(L"file index: too many changes at once under %s, some wait for the next scan", root.c_str()); continue; }   // Windows dropped them
        for (auto* e = (FILE_NOTIFY_INFORMATION*)buf.data();; e = (FILE_NOTIFY_INFORMATION*)((BYTE*)e + e->NextEntryOffset)) {
            if (e->Action == FILE_ACTION_ADDED || e->Action == FILE_ACTION_RENAMED_NEW_NAME) FreshAdd(root + ws(e->FileName, e->FileNameLength / sizeof(wchar_t)));
            if (!e->NextEntryOffset) break;
        }
    }
    CloseHandle(o.hEvent); CloseHandle(h);
}
void WatchRoot(ws root) { HANDLE h = OpenWatch(root); if (h != INVALID_HANDLE_VALUE) WatchLoop(root, h, nullptr); }
// An open watch on a USB drive made Windows refuse to eject it ("DeskBar.exe stopped the removal", 10 Dec). Windows asks the holder of a handle
// first (DBT_DEVICEQUERYREMOVE): the watch is closed then, and opened again if the eject fails or the drive comes back. All on one thread.
struct DriveWatch { ws root; HANDLE stop; HDEVNOTIFY note; std::thread t; };
std::vector<std::unique_ptr<DriveWatch>> g_watches;
void StopWatch(DriveWatch& d) { if (d.t.joinable()) { SetEvent(d.stop); d.t.join(); CloseHandle(d.stop); } }
void DropWatch(size_t i) { StopWatch(*g_watches[i]); if (g_watches[i]->note) UnregisterDeviceNotification(g_watches[i]->note); g_watches.erase(g_watches.begin() + i); }
void StartWatch(HWND wnd, const ws& root) {
    for (size_t i = g_watches.size(); i--;) if (EqI(g_watches[i]->root, root)) DropWatch(i);
    HANDLE h = OpenWatch(root); if (h == INVALID_HANDLE_VALUE) return;
    auto d = std::make_unique<DriveWatch>(); d->root = root; d->stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DEV_BROADCAST_HANDLE f{}; f.dbch_size = sizeof f; f.dbch_devicetype = DBT_DEVTYP_HANDLE; f.dbch_handle = h;
    d->note = RegisterDeviceNotificationW(wnd, &f, DEVICE_NOTIFY_WINDOW_HANDLE);
    d->t = std::thread([root, h, stop = d->stop] { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL); WatchLoop(root, h, stop); });
    g_watches.push_back(std::move(d));
}
constexpr UINT kWatchMsg = WM_APP + 1; std::atomic<HWND> g_driveWnd{};   // FreshWatch below: the watches are only touched on this thread
LRESULT CALLBACK DriveProc(HWND wnd, UINT m, WPARAM w, LPARAM l) {
    if (m == kWatchMsg) {
        std::vector<ws> back;
        for (auto& d : g_watches) if (w & (1u << (towupper(d->root[0]) - L'A'))) { if (l) { if (!d->t.joinable()) back.push_back(d->root); } else { StopWatch(*d); Log(L"file index: let go of %s (the card is being ejected)", d->root.c_str()); } }
        for (auto& r : back) StartWatch(wnd, r);
        return 0;
    }
    if (m != WM_DEVICECHANGE || !l) return DefWindowProcW(wnd, m, w, l);
    auto* hdr = (DEV_BROADCAST_HDR*)l;
    if (hdr->dbch_devicetype == DBT_DEVTYP_HANDLE) {
        HDEVNOTIFY note = ((DEV_BROADCAST_HANDLE*)l)->dbch_hdevnotify;
        for (size_t i = 0; i < g_watches.size(); i++) {
            if (g_watches[i]->note != note) continue;
            ws root = g_watches[i]->root;
            if (w == DBT_DEVICEQUERYREMOVE || w == DBT_DEVICEREMOVEPENDING) { StopWatch(*g_watches[i]); Log(L"file index: let go of %s (it is being removed)", root.c_str()); }
            else if (w == DBT_DEVICEREMOVECOMPLETE) DropWatch(i);
            else if (w == DBT_DEVICEQUERYREMOVEFAILED) StartWatch(wnd, root);
            break;
        }
    } else if (hdr->dbch_devicetype == DBT_DEVTYP_VOLUME && w == DBT_DEVICEARRIVAL) {   // a drive plugged in while the bar runs
        DWORD mask = ((DEV_BROADCAST_VOLUME*)l)->dbcv_unitmask;
        for (auto& r : Roots()) if (mask & (1u << (towupper(r[0]) - L'A'))) StartWatch(wnd, r);
    }
    return TRUE;
}
// Every fixed or removable drive, whole (projects live in C:\ too); what changes all the time there (Windows, Program Files, app data) is left out by FreshSkip.
void FreshStart() {
    g_freshLoading = true; std::thread(FreshLoad).detach();   // on the screen thread a long list held the bar up until the supervisor restarted it
    std::thread([] {   // its own hidden top-level window: a message-only one does not hear that a drive arrived
        WNDCLASSW wc{}; wc.lpfnWndProc = DriveProc; wc.hInstance = GetModuleHandleW(nullptr); wc.lpszClassName = L"DB3.Drives"; RegisterClassW(&wc);
        HWND wnd = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, wc.hInstance, nullptr);
        g_driveWnd = wnd; for (auto& r : Roots()) StartWatch(wnd, r);
        MSG msg; while (GetMessageW(&msg, nullptr, 0, 0) > 0) DispatchMessageW(&msg);
    }).detach();
}
void FreshPrune() {   // a scan that started at g_scanStart has everything older than that
    uint64_t s = g_scanStart; if (!s) return; std::lock_guard<std::mutex> l(g_fmu); if (std::erase_if(g_fresh, [&](const Fresh& f) { return f.t < s; })) g_freshDirty = true;
}

// ---------------------------------------------------------------- searching
struct Hit { uint32_t i; double s; };
std::vector<std::string> Tokens(const std::string& folded);
bool WordStart(std::string_view n, const std::string& t);
// How well a name fits, and how much where it lives counts: shared by the index search and by StillMatching, so a row keeps its place when the answer arrives.
static double NameScore(std::string_view name, std::string_view stem, bool dir, const std::string& qs, const std::string& first, bool inName) {
    double v = stem == qs ? 120 : name.compare(0, first.size(), first) == 0 ? 100 : WordStart(name, first) ? 85 : name.find(first) != std::string_view::npos ? 55 : 45;
    if (!inName) v -= 8;
    return v + (dir ? 3 : 0) - std::min(10.0, name.size() * 0.08);
}
static double PlaceScore(const std::vector<std::string_view>& chain, int depth) {   // chain: the folded folders above it, top-level one first
    static const std::string user = [] { ws h = FileNameOf(KnownFolder(FOLDERID_Profile)); return FoldName(h.c_str(), h.size()); }();
    double s = -std::min(12.0, depth * 0.8);
    bool mine = chain.size() >= 2 && chain[0] == "users" && chain[1] == user, app = mine && chain.size() >= 3 && chain[2] == "appdata";
    bool sys = !chain.empty() && (chain[0] == "windows" || chain[0] == "programdata" || chain[0] == "program files" || chain[0] == "program files (x86)");
    bool noise = false; for (auto n : chain) if (n == "node_modules" || n == ".git" || n == "site-packages" || n == "winsxs" || n == ".cache" || n == "__pycache__") { noise = true; break; }
    if (mine && !app) s += 5; else if (app || sys) s -= 6;
    if (noise) s -= 10;
    return s;
}
// The new files that fit a query, scored the way Rank scores the index (same words rule, same name scores, the same bonus for your own folders), best first.
std::vector<std::pair<ws, double>> FreshFind(const std::string& folded) {
    std::vector<std::pair<ws, double>> out; auto toks = Tokens(folded); size_t total = 0; for (auto& t : toks) total += t.size(); if (toks.empty() || total < 2) return out;
    std::string qs; for (auto& t : toks) qs += (qs.empty() ? "" : " ") + t;
    static const std::string mine = [] { ws p = KnownFolder(FOLDERID_Profile); return FoldName(p.c_str(), p.size()); }();
    std::lock_guard<std::mutex> l(g_fmu);
    for (auto& f : g_fresh) {
        bool inName = true, ok = true;
        for (auto& t : toks) if (f.name.find(t) == std::string::npos) { inName = false; if (f.dirs.find(t) == std::string::npos) { ok = false; break; } }
        if (!ok || std::none_of(toks.begin(), toks.end(), [&](const std::string& t) { return f.name.find(t) != std::string::npos; })) continue;   // as in Rank: a word must be in the name itself, the others may be in a folder above
        std::string_view stem = f.name; if (!f.dir) { size_t dot = stem.rfind('.'); if (dot != std::string_view::npos && dot > 0) stem = stem.substr(0, dot); }
        double v = stem == qs ? 120 : f.name.compare(0, toks[0].size(), toks[0]) == 0 ? 100 : WordStart(f.name, toks[0]) ? 85 : f.name.find(toks[0]) != std::string::npos ? 55 : 45;
        if (!inName) v -= 8; v += f.dir ? 3 : 0; v -= std::min(10.0, f.name.size() * 0.08);
        v -= std::min(12.0, (double)std::count(f.path.begin(), f.path.end(), L'\\') * 0.8); if (f.dirs.compare(0, mine.size(), mine) == 0) v += 5;
        out.push_back({f.path, v});
    }
    std::sort(out.begin(), out.end(), [](auto& a, auto& b) { return a.second > b.second; }); if (out.size() > 20) out.resize(20); return out;
}
std::vector<std::string> Tokens(const std::string& folded) {   // words; a path separator or a wildcard also separates ("docs\report", "*.pdf")
    std::vector<std::string> t; std::string cur;
    for (char c : folded) { if (c == ' ' || c == '\\' || c == '/' || c == '*' || c == '?' || c == '\t') { if (!cur.empty()) t.push_back(cur); cur.clear(); } else cur += c; }
    if (!cur.empty()) t.push_back(cur); return t;
}
bool WordStart(std::string_view n, const std::string& t) {
    size_t i = 0; while ((i = n.find(t, i)) != std::string_view::npos) { if (i == 0 || !(isalnum((unsigned char)n[i - 1]) || (unsigned char)n[i - 1] >= 0x80)) return true; i++; } return false;
}
// The best matches for a query, best first (at most `keep`). Names must hold every word, or have it in one of the folders above them
// ("report 2024" finds report.docx inside a folder called 2024). Returns empty when `cancelled` says a newer query has arrived.
std::vector<Hit> Rank(const Index& ix, const std::string& folded, size_t keep, const std::function<bool()>& cancelled, unsigned maxThreads = 0) {   // 0: as many cores as help
    std::vector<Hit> out; auto toks = Tokens(folded); size_t total = 0; for (auto& t : toks) total += t.size(); if (toks.empty() || total < 2) return out;
    std::string qs; for (auto& t : toks) qs += (qs.empty() ? "" : " ") + t;
    std::vector<size_t> order(toks.size()); for (size_t k = 0; k < order.size(); k++) order[k] = k;
    std::stable_sort(order.begin(), order.end(), [&](size_t x, size_t y) { return toks[x].size() > toks[y].size(); });   // the longest word is the rarest: scan for that one first
    // The folded names are cut into slices at name boundaries and each slice is searched on its own core: a word never spans two names (they end with
    // '\n'), so the slices are independent, and hits come back in index order once they are joined. Small indexes stay on one thread.
    std::vector<Hit> hits; const char* b = ix.low; const char* e = b + ix.lowBytes;
    unsigned cores = maxThreads ? maxThreads : std::max(1u, std::min(8u, std::thread::hardware_concurrency()));
    size_t slices = ix.lowBytes < (8u << 20) ? 1 : std::min<size_t>(cores, ix.lowBytes / (4u << 20));
    std::vector<const char*> cut{b}; for (size_t k = 1; k < slices; k++) { const char* c = b + ix.lowBytes * k / slices; c = (const char*)memchr(c, '\n', e - c); c = c ? c + 1 : e; if (c > cut.back() && c < e) cut.push_back(c); } cut.push_back(e);
    std::atomic<size_t> found{0}; std::atomic<bool> stop{false};
    for (size_t a : order) {   // one pass is enough unless a word only exists in a folder name above the file: then each word takes a turn
    const std::string& anchor = toks[a]; if (anchor.size() < 2) continue;
    auto scan = [&](const char* from, const char* to, std::vector<Hit>& mine) {
        std::boyer_moore_horspool_searcher<const char*> bmh(anchor.data(), anchor.data() + anchor.size()); const char* p = from; size_t alen = anchor.size(); constexpr size_t kChunk = 4u << 20;
        while (p < to) {
            if (stop || cancelled()) { stop = true; return; }
            const char* lim = (size_t)(to - p) > kChunk ? p + kChunk : to;
            const char* f = std::search(p, lim, bmh);
            if (f == lim) { if (lim == to) break; p = lim - (alen - 1); continue; }   // overlap, so a match across the chunk edge is not lost
            uint32_t off = (uint32_t)(f - b), ei = (uint32_t)(std::upper_bound(ix.noff, ix.noff + ix.count + 1, off) - ix.noff) - 1;
            p = b + ix.noff[ei + 1];   // one hit per name
            std::string_view name = ix.Folded(ei); bool inName = true, ok = true;
            for (size_t k = 0; k < toks.size() && ok; k++) {
                if (k == a || name.find(toks[k]) != std::string_view::npos) continue;
                inName = false; ok = false;
                for (uint32_t q = ix.parent[ei]; !(q & kRoot); q = ix.parent[q]) if (ix.Folded(q).find(toks[k]) != std::string_view::npos) { ok = true; break; }
            }
            if (!ok) continue;
            bool d = ix.dir[ei]; std::string_view stem = name; if (!d) { size_t dot = stem.rfind('.'); if (dot != std::string_view::npos && dot > 0) stem = stem.substr(0, dot); }
            mine.push_back({ei, NameScore(name, stem, d, qs, toks[0], inName)});
            if (++found >= 3000000) return;
        }
    };
    size_t n = cut.size() - 1; std::vector<std::vector<Hit>> part(n);
    if (n == 1) scan(cut[0], cut[1], part[0]);
    else { std::vector<std::thread> th; for (size_t k = 1; k < n; k++) th.emplace_back(scan, cut[k], cut[k + 1], std::ref(part[k])); scan(cut[0], cut[1], part[0]); for (auto& t : th) t.join(); }
    if (stop) return {};
    for (auto& v : part) hits.insert(hits.end(), v.begin(), v.end());
    if (toks.size() == 1 || hits.size() >= 30 || found >= 3000000) break;
    }
    std::sort(hits.begin(), hits.end(), [](const Hit& x, const Hit& y) { return x.i < y.i; }); hits.erase(std::unique(hits.begin(), hits.end(), [](const Hit& x, const Hit& y) { return x.i == y.i; }), hits.end());
    size_t top = std::min<size_t>(hits.size(), 20000);   // the best by name; then where each one lives decides, so a common name (readme) doesn't fill the list with Program Files
    std::partial_sort(hits.begin(), hits.begin() + top, hits.end(), [](const Hit& x, const Hit& y) { return x.s > y.s; }); hits.resize(top);
    std::vector<std::string_view> chain;   // the folders above one hit, top-level one first: ("users", "me", "documents", ...)
    for (auto& h : hits) {
        chain.clear(); uint32_t q = ix.parent[h.i]; while (!(q & kRoot)) { chain.push_back(ix.Folded(q)); q = ix.parent[q]; }
        std::reverse(chain.begin(), chain.end()); int depth = (int)chain.size() + 1; for (char c : ix.roots[q & ~kRoot]) depth += c == '\\';
        h.s += PlaceScore(chain, depth);
    }
    size_t keepN = std::min(hits.size(), keep); std::partial_sort(hits.begin(), hits.begin() + keepN, hits.end(), [](const Hit& x, const Hit& y) { return x.s > y.s; }); hits.resize(keepN); return hits;
}

struct Req { ws q; uint64_t id; std::function<void(std::vector<Result>)> cb; };
std::mutex g_rmu; std::condition_variable g_rcv; Req g_req; std::atomic<uint64_t> g_latest{0}; bool g_haveReq = false;
void Worker() {
    for (;;) {
        Req r; { std::unique_lock<std::mutex> l(g_rmu); g_rcv.wait(l, [] { return g_haveReq; }); r = std::move(g_req); g_haveReq = false; }
        std::shared_ptr<const Index> ix = Acquire();
        std::vector<Result> out; ws q = Trim(r.q); std::string fq = FoldName(q.c_str(), q.size());
        for (auto& f : FreshFind(fq)) {   // files made since the last scan: checked first, so they are never crowded out of the 40
            WIN32_FILE_ATTRIBUTE_DATA fa{}; if (!GetFileAttributesExW(f.first.c_str(), GetFileExInfoStandard, &fa)) continue;
            bool d = fa.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY; ws sub = Shorten(DirOf(f.first)); if (!d) sub += L"  ·  " + Ago(fa.ftLastWriteTime);
            out.push_back({d ? RKind::Folder : RKind::File, FileNameOf(f.first), sub, f.first, f.second * 0.7});
        }
        if (!ix) { if (r.id == g_latest) UiPost([cb = r.cb, out = std::move(out)]() mutable { cb(std::move(out)); }); continue; }
        auto hits = Rank(*ix, fq, 400, [&] { return r.id != g_latest; });
        if (r.id != g_latest) continue;
        std::set<ws> have; for (auto& o : out) have.insert(Lower(o.target));
        for (auto& h : hits) {   // the ones that are still there, with their real names
            if (out.size() >= 40) break;
            ws path = Widen(ix->Path(h.i)); bool d = ix->dir[h.i]; WIN32_FILE_ATTRIBUTE_DATA fa{}; if (have.count(Lower(path))) continue;
            if (!GetFileAttributesExW((path.size() >= 248 ? L"\\\\?\\" + path : path).c_str(), GetFileExInfoStandard, &fa)) continue;   // deleted since the scan
            ws sub = Shorten(DirOf(path)); if (!d) sub += L"  ·  " + Ago(fa.ftLastWriteTime);
            out.push_back({d ? RKind::Folder : RKind::File, FileNameOf(path), sub, path, h.s * 0.7});
        }
        if (r.id == g_latest) UiPost([cb = r.cb, out = std::move(out)]() mutable { cb(std::move(out)); });
        g_lastUse = Now();   // the idle minutes count from the end of the last search
    }
}
}

void FileIndexWarm() {   // reads ahead the part every search walks (the folded names), so typing right away is not slowed by the disk
    std::thread([] {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL); auto ix = Acquire(); if (!ix) return;
        WIN32_MEMORY_RANGE_ENTRY m{(void*)ix->low, (SIZE_T)ix->lowBytes}; PrefetchVirtualMemory(GetCurrentProcess(), 1, &m, 0);
    }).detach();
}

int FileIndexBuild() { return FileIndexBuildMain(); }   // --buildindex

// The same rule as the search itself (every word in the name or a folder above it, one at least in the name), so nothing kept here is something it would not find.
std::vector<Result> StillMatching(const ws& query, std::vector<Result> shown) {
    ws q = Trim(query); std::string fq = FoldName(q.c_str(), q.size()); auto toks = Tokens(fq); size_t total = 0; for (auto& t : toks) total += t.size(); if (toks.empty() || total < 2) return {};
    std::string qs; for (auto& t : toks) qs += (qs.empty() ? "" : " ") + t;
    std::erase_if(shown, [&](Result& r) {
        ws n = FileNameOf(r.target), d = DirOf(r.target); std::string name = FoldName(n.c_str(), n.size()), dirs = FoldName(d.c_str(), d.size()); bool inName = true, any = false;
        for (auto& t : toks) if (name.find(t) != std::string::npos) any = true; else { inName = false; if (dirs.find(t) == std::string::npos) return true; }
        if (!any) return true;
        bool dir = r.kind == RKind::Folder; std::string_view stem = name; if (!dir) { size_t dot = stem.rfind('.'); if (dot != std::string_view::npos && dot > 0) stem = stem.substr(0, dot); }
        std::vector<std::string_view> chain; std::string_view rest = dirs; for (size_t p; (p = rest.find('\\')) != std::string_view::npos; rest.remove_prefix(p + 1)) chain.push_back(rest.substr(0, p));
        chain.push_back(rest); chain.erase(chain.begin()); std::erase_if(chain, [](std::string_view c) { return c.empty(); });   // without the drive
        r.score = (NameScore(name, stem, dir, qs, toks[0], inName) + PlaceScore(chain, (int)chain.size() + 1)) * 0.7;
        return false;
    });
    return shown;
}

void FreshWatch(DWORD mask, bool on) {   // waits until the handles are closed, so the eject that follows is not refused by us
    DWORD_PTR r = 0; if (HWND w = g_driveWnd) SendMessageTimeoutW(w, kWatchMsg, mask, on, SMTO_ABORTIFHUNG, 3000, &r);
}
void SearchFiles(const ws& q, std::function<void(std::vector<Result>)> cb) {
    static std::once_flag once; std::call_once(once, [] { std::thread(Worker).detach(); });
    uint64_t id = ++g_latest; { std::lock_guard<std::mutex> l(g_rmu); g_req = {q, id, std::move(cb)}; g_haveReq = true; } g_rcv.notify_one();
}
void FileIndexStart() {
    FreshStart();   // from now on, new files are searchable at once (see "what is new since the last scan")
    // Once, in the background: prove the saved list sound (it reads the whole offset table) and let it go again, so a later Start or search maps it at once.
    std::thread([] { Sleep(10000); SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL); LoadNewest(); DropIfIdle(0); }).detach();
    UiTimer(60000, [] { DropIfIdle(kIdleMs); });
    std::thread([] { for (;;) { Sleep(5000); FreshSave(); } }).detach();
    bool fresh = false; auto files = IndexFiles();
    if (!files.empty()) { WIN32_FILE_ATTRIBUTE_DATA fa{}; if (GetFileAttributesExW((IndexDir() + L"\\" + files[0]).c_str(), GetFileExInfoStandard, &fa)) { FILETIME n; GetSystemTimeAsFileTime(&n); ULARGE_INTEGER a, b; a.LowPart = n.dwLowDateTime; a.HighPart = n.dwHighDateTime; b.LowPart = fa.ftLastWriteTime.dwLowDateTime; b.HighPart = fa.ftLastWriteTime.dwHighDateTime; fresh = (a.QuadPart - b.QuadPart) < 6ull * 3600 * 10000000; } }
    // The scan reads the whole disk: it runs as a low-priority process, only when the saved list is old (or there is none yet), and rarely.
    UiOnce(fresh ? 30 * 60000 : 3 * 60000, [] { SpawnScan(); UiTimer(3 * 3600 * 1000, [] { SpawnScan(); }); });
}

// ---------------------------------------------------------------- tests
namespace {
ws TempIndexPath() { wchar_t t[MAX_PATH]; GetTempPathW(MAX_PATH, t); return ws(t) + L"db3-selftest-index.bin"; }
std::vector<std::string> RankedPaths(const Index& ix, const ws& q, size_t keep = 10) {
    std::vector<std::string> v; ws qq = Trim(q); for (auto& h : Rank(ix, FoldName(qq.c_str(), qq.size()), keep, [] { return false; })) v.push_back(ix.Path(h.i)); return v;
}
}

bool FileIndexSelfTest(ws& detail) {
    Builder b; uint32_t r1 = b.AddRoot(L"C:\\Users\\me"), r2 = b.AddRoot(L"D:\\");   // the order a walk produces: each folder before what is inside it
    uint32_t docs = b.Add(r1, L"Docs", true); b.Add(docs, L"a.txt", false); uint32_t sub = b.Add(docs, L"Sub", true); b.Add(sub, L"B.PDF", false);
    uint32_t games = b.Add(r2, L"Games", true); b.Add(games, L"x.exe", false); b.Add(r1, L"top.txt", false);
    uint32_t gr = b.Add(r1, L"Εργασία", true); b.Add(gr, L"Έκθεση ΤΕΛΙΚΗ.docx", false); b.Add(r1, L"Straße.txt", false);
    ws path = TempIndexPath(); if (!WriteIndex(path, b)) { detail = L"could not write the index"; return false; }
    auto pix = std::make_unique<Index>(); Index& ix = *pix; if (!ix.Open(path)) { detail = L"could not open what was written"; pix.reset(); DeleteFileW(path.c_str()); return false; }
    const wchar_t* want[] = {L"C:\\Users\\me\\Docs", L"C:\\Users\\me\\Docs\\a.txt", L"C:\\Users\\me\\Docs\\Sub", L"C:\\Users\\me\\Docs\\Sub\\B.PDF", L"D:\\Games", L"D:\\Games\\x.exe",
        L"C:\\Users\\me\\top.txt", L"C:\\Users\\me\\Εργασία", L"C:\\Users\\me\\Εργασία\\Έκθεση ΤΕΛΙΚΗ.docx", L"C:\\Users\\me\\Straße.txt"};
    bool ok = ix.count == std::size(want);
    for (size_t i = 0; ok && i < ix.count; i++) {   // a depth is the number of backslashes in the full path
        ws got = Widen(ix.Path(i)); int depth = 0; for (wchar_t c : ws(want[i])) depth += c == L'\\';
        if (got != want[i] || ix.Depth(i) != depth) { detail = got + L" (depth " + std::to_wstring(ix.Depth(i)) + L")"; ok = false; }
    }
    auto first = [&](const wchar_t* q) { auto v = RankedPaths(ix, q); return v.empty() ? ws() : Widen(v[0]); };
    auto has = [&](const wchar_t* q, const wchar_t* p) { for (auto& x : RankedPaths(ix, q)) if (Widen(x) == p) return true; return false; };
    if (ok && !has(L"b.pdf", L"C:\\Users\\me\\Docs\\Sub\\B.PDF")) { detail = L"b.pdf not found"; ok = false; }                                                  // case-insensitive
    if (ok && !has(L"εργασια", L"C:\\Users\\me\\Εργασία")) { detail = L"accent-free Greek not found"; ok = false; }                                      // accents folded
    if (ok && !has(L"ΕΚΘΕΣΗ τελικη", L"C:\\Users\\me\\Εργασία\\Έκθεση ΤΕΛΙΚΗ.docx")) { detail = L"two Greek words not found"; ok = false; }                // final sigma, all words
    if (ok && !has(L"εργασια εκθεση", L"C:\\Users\\me\\Εργασία\\Έκθεση ΤΕΛΙΚΗ.docx")) { detail = L"word from the folder above not found"; ok = false; }   // a word may sit in a parent folder
    if (ok && !has(L"*.pdf", L"C:\\Users\\me\\Docs\\Sub\\B.PDF")) { detail = L"wildcard not found"; ok = false; }
    if (ok && first(L"top") != L"C:\\Users\\me\\top.txt") { detail = L"ranking: " + first(L"top"); ok = false; }
    if (ok && !RankedPaths(ix, L"nothing-like-this").empty()) { detail = L"a miss found something"; ok = false; }
    if (ok) detail = std::to_wstring(ix.count) + L" entries, " + std::to_wstring(ix.roots.size()) + L" roots, " + std::to_wstring(ix.bytes) + L" bytes mapped";
    pix.reset(); DeleteFileW(path.c_str());
    if (ok) {   // a big index is searched on several cores at once: the same results, in the same order, as one core finds them
        Builder big; uint32_t r = big.AddRoot(L"C:\\Users\\me"); uint32_t folder = r; uint32_t seed = 12345;
        for (int i = 0; i < 700000; i++) {
            if (i % 500 == 0) folder = big.Add(r, Fmt(L"Folder %d", i / 500).c_str(), true);
            seed = seed * 1103515245u + 12345u; big.Add(folder, Fmt(L"file %05u note%s.txt", (seed >> 8) % 100000, i % 977 == 0 ? L" report" : L"").c_str(), false);
        }
        ws bp = TempIndexPath() + L".big"; auto bix = std::make_unique<Index>();
        if (!WriteIndex(bp, big) || !bix->Open(bp)) { detail = L"could not write or open the big index"; ok = false; }
        else {
            auto same = [&](const char* q, ws& timing) {
                uint64_t t = Now(); auto one = Rank(*bix, q, 400, [] { return false; }, 1); uint64_t t1 = Now() - t;
                t = Now(); auto all = Rank(*bix, q, 400, [] { return false; }, 0); uint64_t t2 = Now() - t;
                timing += Fmt(L" %S: one core %d ms, all cores %d ms;", q, (int)t1, (int)t2);
                if (one.size() != all.size() || one.empty()) return false;
                for (size_t i = 0; i < one.size(); i++) if (one[i].i != all[i].i || one[i].s != all[i].s) return false;
                return true;
            };
            ws timing; bool cancelledEmpty = Rank(*bix, "note", 400, [] { return true; }, 0).empty();
            if (!same("note", timing) || !same("report", timing) || !same("folder 12 note", timing) || !cancelledEmpty) { detail = L"several cores gave other results than one:" + timing; ok = false; }
            else detail += L"; big index of " + std::to_wstring(bix->count) + L" entries:" + timing;
        }
        bix.reset(); DeleteFileW(bp.c_str());
    }
    return ok;
}

// A real scan of a small folder, saved and mapped exactly as a rescan does it: the path that crashed the bar after every rescan. Everything is indexed now
// (a .dll, a hidden system file); only the Recycle Bin / System Volume Information folders are left out.
// A file made in a watched folder is found by search within a second, long before any scan, and so is what is inside a folder moved there; it is still
// found after a restart of the bar; one in AppData is not kept; a deleted one goes.
bool FreshSelfTest(ws& detail) {
    ws root = KnownFolder(FOLDERID_Profile) + Fmt(L"\\db3-selftest-fresh-%lu", GetCurrentProcessId()); CreateDirectoryW(root.c_str(), nullptr);
    std::thread([root] { WatchRoot(root); }).detach(); Sleep(300);   // the watch has to be in place before the file appears
    ws file = root + L"\\zqxv brand new notes.txt"; HANDLE h = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr); if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    int ms = 0; bool found = false;
    for (; ms < 3000 && !found; ms += 50) { Sleep(50); for (auto& f : FreshFind("zqxv notes")) if (EqI(f.first, file)) found = true; }
    bool skipped = FreshSkip(KnownFolder(FOLDERID_LocalAppData) + L"\\x\\new.txt") && FreshSkip(root + L"\\report.docx.crdownload") && !FreshSkip(file);
    wchar_t tp[MAX_PATH]; GetTempPathW(MAX_PATH, tp); ws away = ws(tp) + Fmt(L"db3-selftest-move-%lu", GetCurrentProcessId()), in = root + L"\\moved";   // temp is in AppData: unseen until moved
    CreateDirectoryW(away.c_str(), nullptr); h = CreateFileW((away + L"\\qwvx inside.txt").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr); if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    bool moved = false; if (MoveFileW(away.c_str(), in.c_str())) for (int i = 0; i < 60 && !moved; i++) { Sleep(50); moved = !FreshFind("qwvx inside").empty(); }
    // A restart, with the watcher reporting a file while the saved list is still being read: nothing is lost or listed twice, and the file is not cut down.
    FreshSave(); { std::lock_guard<std::mutex> l(g_fmu); g_fresh.clear(); }
    g_freshLoading = true; FreshKeep(file, false, Now()); FreshSave(); FreshLoad();
    size_t copies; { std::lock_guard<std::mutex> l(g_fmu); copies = std::count_if(g_fresh.begin(), g_fresh.end(), [&](const Fresh& f) { return EqI(f.path, file); }); }
    bool kept = copies == 1 && !FreshFind("qwvx inside").empty();
    DeleteFileW(file.c_str()); DeleteFileW((in + L"\\qwvx inside.txt").c_str()); RemoveDirectoryW(in.c_str()); RemoveDirectoryW(root.c_str());
    detail = Fmt(L"found after %d ms: %d, inside a moved folder: %d, kept over a restart: %d, app data and downloads in progress left out: %d", ms, (int)found, (int)moved, (int)kept, (int)skipped); return found && moved && kept && skipped;
}
// The bar lets go of the list after idle minutes, but never under a search that still reads it, and a list already proven sound maps again without the long check.
bool FileIndexIdleSelfTest(ws& detail) {
    Builder b; uint32_t r = b.AddRoot(L"C:\\t"); for (int i = 0; i < 50; i++) b.Add(r, Fmt(L"n%d.txt", i).c_str(), false);
    ws path = TempIndexPath(); if (!WriteIndex(path, b)) { detail = L"could not write"; return false; }
    std::shared_ptr<const Index> keepReal; { std::lock_guard<std::mutex> l(g_mu); keepReal = std::move(g_ix); }
    auto ix = std::make_shared<Index>(); bool opened = ix->Open(path); auto again = std::make_unique<Index>(); bool quick = again->Open(path, true) && again->count == 50; again.reset();
    { std::lock_guard<std::mutex> l(g_mu); g_ix = ix; } g_lastUse = Now();
    DropIfIdle(kIdleMs); bool keptWhileUsed; { std::lock_guard<std::mutex> l(g_mu); keptWhileUsed = g_ix != nullptr; }
    std::shared_ptr<const Index> held = ix; ix.reset(); g_lastUse = Now() - kIdleMs - 1;
    DropIfIdle(kIdleMs); bool dropped; { std::lock_guard<std::mutex> l(g_mu); dropped = g_ix == nullptr; }
    bool stillReadable = held->count == 50 && held->Path(7) == "C:\\t\\n7.txt"; held.reset();
    { std::lock_guard<std::mutex> l(g_mu); g_ix = std::move(keepReal); }
    DeleteFileW(path.c_str());
    detail = Fmt(L"opened %d, re-mapped without the check %d, kept while in use %d, let go when idle %d, a running search keeps reading %d", (int)opened, (int)quick, (int)keptWhileUsed, (int)dropped, (int)stillReadable);
    return opened && quick && keptWhileUsed && dropped && stillReadable;
}

bool FileIndexScanSelfTest(ws& detail) {
    ws root = KnownFolder(FOLDERID_Profile) + L"\\db3-index-scan";
    SHCreateDirectoryExW(nullptr, (root + L"\\a\\b").c_str(), nullptr); SHCreateDirectoryExW(nullptr, (root + L"\\$Recycle.Bin").c_str(), nullptr);
    { std::string z = "x"; for (auto n : {L"\\top.txt", L"\\a\\one.txt", L"\\a\\b\\deep.docx", L"\\a\\skip.dll", L"\\a\\hidden.sys", L"\\$Recycle.Bin\\bin.txt"}) WriteAtomic(root + n, z); }
    SetFileAttributesW((root + L"\\a\\hidden.sys").c_str(), FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM);
    Builder b; Walk(root, 5000, b, 1000);
    ws path = TempIndexPath(); bool wrote = WriteIndex(path, b); auto pix = std::make_unique<Index>(); Index& ix = *pix; bool opened = wrote && ix.Open(path);
    std::set<std::string> got, want; std::string r8 = Narrow(root);
    for (auto n : {"\\a", "\\a\\b", "\\top.txt", "\\a\\one.txt", "\\a\\b\\deep.docx", "\\a\\skip.dll", "\\a\\hidden.sys"}) want.insert(r8 + n);   // not the Recycle Bin folder or what is in it
    if (opened) for (size_t i = 0; i < ix.count; i++) got.insert(ix.Path(i));
    bool found = false; if (opened) { auto v = RankedPaths(ix, L"deep"); found = !v.empty() && v[0] == r8 + "\\a\\b\\deep.docx"; }
    pix.reset();
    SetFileAttributesW((root + L"\\a\\hidden.sys").c_str(), FILE_ATTRIBUTE_NORMAL);
    for (auto n : {L"\\a\\b\\deep.docx", L"\\a\\one.txt", L"\\a\\skip.dll", L"\\a\\hidden.sys", L"\\top.txt", L"\\$Recycle.Bin\\bin.txt"}) DeleteFileW((root + n).c_str());
    for (auto n : {L"\\a\\b", L"\\a", L"\\$Recycle.Bin", L""}) RemoveDirectoryW((root + n).c_str());
    DeleteFileW(path.c_str());
    detail = std::to_wstring(b.Count()) + L" entries saved, mapped and searched"; return opened && got == want && found;
}

// --indexquery "words" file: runs one search on the saved index and writes the best matches with their scores and the time taken (a developer check).
void FileIndexQuery(const ws& q, const ws& file) {
    LoadNewest(); std::shared_ptr<const Index> ix; { std::lock_guard<std::mutex> l(g_mu); ix = g_ix; }
    std::string out; if (!ix) { WriteAtomic(file, "no index"); return; }
    uint64_t t = Now(); ws qq = Trim(q); auto hits = Rank(*ix, FoldName(qq.c_str(), qq.size()), 400, [] { return false; }); uint64_t ms = Now() - t;
    out += Narrow(Fmt(L"%d hits kept, %d ms\n", (int)hits.size(), (int)ms));
    for (size_t i = 0; i < hits.size() && i < 25; i++) out += Narrow(Fmt(L"%6.1f  ", hits[i].s)) + ix->Path(hits[i].i) + "\n";
    WriteAtomic(file, out);
}

void FileIndexMemReport(const ws& file) {
    PROCESS_MEMORY_COUNTERS_EX a{sizeof a}; GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&a, sizeof a);
    uint64_t t = Now(); LoadNewest(); uint64_t ms = Now() - t;
    std::shared_ptr<const Index> ix; { std::lock_guard<std::mutex> l(g_mu); ix = g_ix; }
    uint64_t t2 = Now(); size_t hits = 0; if (ix) hits = Rank(*ix, "readme", 400, [] { return false; }).size(); uint64_t ms2 = Now() - t2;   // one search over everything, for the timing
    PROCESS_MEMORY_COUNTERS_EX b{sizeof b}; GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS*)&b, sizeof b);
    WriteAtomic(file, Narrow(Fmt(L"entries %d, mapped in %d ms, file %d MB, one search %d ms (%d hits kept), private memory +%d MB, working set +%d MB", ix ? (int)ix->count : 0, (int)ms, ix ? (int)(ix->bytes >> 20) : 0, (int)ms2, (int)hits,
        (int)((b.PrivateUsage - a.PrivateUsage) >> 20), (int)((b.WorkingSetSize - a.WorkingSetSize) >> 20))));
}
