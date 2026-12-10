#include "pch.h"
#include "app.h"
#include <winhttp.h>

// "Report a bug": a small notepad that sends what you type (plus DeskBar's build, Windows version, screens and recent log) to the owner's Google Form,
// where Claude reads it later. Off unless S.bugReports is on: only the copy installed from DeskBar-Setup-Bugs.exe turns it on (install.cpp).
// The form takes anonymous answers, so nothing secret lives in this exe.
namespace {
// shortcut: the form is fixed at build time; to move to another form, change these two and publish.
const wchar_t* kFormPost = L"https://docs.google.com/forms/d/e/1FAIpQLSerXcJ-ztyA7ffOJmqfYZWivIRIr5ByGf7IG-ByocP2SqNf3A/formResponse";   // https://docs.google.com/forms/d/e/<form id>/formResponse
const char* kFormEntry = "entry.563252164";      // entry.<number> of the form's paragraph question

// Where each app writes down a crash. DeskDrawer and DeskTune: "yyyy-MM-dd HH:mm:ss fatal" heads an entry that closed the app ("window" and
// "task" ones were caught and the app went on). DeskBar: every entry of crash.txt is one (crash.txt is written by the crash filter and the watchdog).
std::vector<std::pair<ws, ws>> CrashFiles() {
    ws la = KnownFolder(FOLDERID_LocalAppData);
    return {{L"DeskBar crash.txt", DataPath(L"crash.txt")}, {L"DeskBar stuck.txt", DataPath(L"stuck.txt")}, {L"DeskDrawer crash.log", la + L"\\DeskDrawer\\crash.log"}, {L"DeskTune crash.log", la + L"\\DeskTune\\crash.log"}};
}
HWND g_wnd = nullptr, g_edit = nullptr, g_send = nullptr, g_status = nullptr; HFONT g_font = nullptr;
const UINT WM_SENT = WM_APP + 0x61;

std::string UrlEncode(const std::string& s) {
    std::string o; char b[4];
    for (unsigned char c : s) { if (isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~') o += (char)c; else { sprintf_s(b, "%%%02X", c); o += b; } }
    return o;
}
ws WindowsVersion() {
    HKEY k; wchar_t name[128] = L"", build[32] = L""; DWORD ubr = 0, n;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", 0, KEY_READ, &k) == 0) {
        n = sizeof name; RegQueryValueExW(k, L"ProductName", nullptr, nullptr, (LPBYTE)name, &n);
        n = sizeof build; RegQueryValueExW(k, L"CurrentBuild", nullptr, nullptr, (LPBYTE)build, &n);
        n = sizeof ubr; RegQueryValueExW(k, L"UBR", nullptr, nullptr, (LPBYTE)&ubr, &n); RegCloseKey(k);
    }
    return Fmt(L"%s, build %s.%lu", name, build, ubr);
}
std::string LogTail(size_t maxBytes) {   // the last part of DeskBar's log, whole lines only
    std::string d; if (!ReadAll(DataPath(L"deskbar3.log"), d)) return "(no log)";
    if (d.size() > maxBytes) { d = d.substr(d.size() - maxBytes); auto nl = d.find('\n'); if (nl != std::string::npos) d = d.substr(nl + 1); }
    return d;
}

// Safety for the text that goes to the sheet. Anyone with the form link can send anything, so this only protects the honest reports and the person
// reading them: (1) the text always starts with a fixed marker, so Google Sheets can never read a cell as a formula ("=", "+", "-", "@" first);
// (2) invisible and direction-changing characters and control codes are removed; (3) private bits of the log (Windows user name, PC name, quoted
// window/tray/device names, Wi-Fi and Bluetooth names) are blanked before sending.
std::string StripOdd(const std::string& s) {
    std::string o; o.reserve(s.size());
    for (size_t i = 0; i < s.size(); i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20 && c != '\r' && c != '\n' && c != '\t') continue;
        if (c == 0x7f) continue;
        if (c == 0xE2 && i + 2 < s.size()) { unsigned char b = (unsigned char)s[i + 1], d = (unsigned char)s[i + 2];
            if ((b == 0x80 && ((d >= 0x8B && d <= 0x8F) || (d >= 0xAA && d <= 0xAE))) || (b == 0x81 && d >= 0xA6 && d <= 0xA9)) { i += 2; continue; } }   // zero-width, direction marks and overrides, isolates
        if (c == 0xEF && i + 2 < s.size() && (unsigned char)s[i + 1] == 0xBB && (unsigned char)s[i + 2] == 0xBF) { i += 2; continue; }   // BOM
        o += (char)c;
    }
    return o;
}
void ReplaceAllI(std::string& s, const std::string& what, const std::string& with) {
    if (what.size() < 3) return;
    std::string low = s, w = what; for (auto& ch : low) ch = (char)tolower((unsigned char)ch); for (auto& ch : w) ch = (char)tolower((unsigned char)ch);
    std::string o; size_t i = 0, k;
    while ((k = low.find(w, i)) != std::string::npos) { o.append(s, i, k - i); o += with; i = k + w.size(); }
    o.append(s, i, std::string::npos); s = o;
}
std::string Scrub(std::string s) {
    wchar_t b[256]; DWORD n = 256;
    if (GetUserNameW(b, &n)) ReplaceAllI(s, Narrow(b), "<user>");
    n = 256; if (GetComputerNameW(b, &n)) ReplaceAllI(s, Narrow(b), "<pc>");
    std::string o, line; size_t i = 0;
    while (i <= s.size()) {   // line by line: names in quotes and after "found:" / "forget" are replaced
        size_t e = s.find('\n', i); if (e == std::string::npos) e = s.size();
        line = s.substr(i, e - i);
        for (const char* key : {"bt search found:", "wifi forget"}) { auto k = line.find(key); if (k != std::string::npos) line = line.substr(0, k + strlen(key)) + " <name>"; }
        std::string r; bool q = false;
        for (char ch : line) { if (ch == '"') { q = !q; r += q ? "\"<name>" : "\""; continue; } if (!q) r += ch; }
        if (q) r += "\"";
        o += r; if (e < s.size()) o += '\n'; i = e + 1;
    }
    return o;
}
std::string Safe(const std::string& text, const std::string& details) {
    return std::string("DESKBAR-REPORT\r\n") + StripOdd(text) + StripOdd(Scrub(details));
}
bool Post(const std::string& body) {
    wchar_t host[256], path[2048]; URL_COMPONENTS uc{sizeof uc}; uc.lpszHostName = host; uc.dwHostNameLength = 256; uc.lpszUrlPath = path; uc.dwUrlPathLength = 2048;
    if (!WinHttpCrackUrl(kFormPost, 0, 0, &uc)) return false;
    HINTERNET s = WinHttpOpen(L"DeskBar-bugreport", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, nullptr, nullptr, 0); if (!s) return false;
    WinHttpSetTimeouts(s, 10000, 10000, 20000, 30000);
    bool ok = false; HINTERNET c = WinHttpConnect(s, host, uc.nPort, 0), r = nullptr;
    if (c) r = WinHttpOpenRequest(c, L"POST", path, nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    const wchar_t* hdr = L"Content-Type: application/x-www-form-urlencoded\r\n";
    if (r && WinHttpSendRequest(r, hdr, (DWORD)-1L, (LPVOID)body.data(), (DWORD)body.size(), (DWORD)body.size(), 0) && WinHttpReceiveResponse(r, nullptr)) {
        DWORD code = 0, sz = sizeof code; WinHttpQueryHeaders(r, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, nullptr, &code, &sz, nullptr);
        ok = code == 200;   // Google answers 200 with its "your response has been recorded" page
    }
    if (r) WinHttpCloseHandle(r); if (c) WinHttpCloseHandle(c); WinHttpCloseHandle(s); return ok;
}
void Layout(HWND h) {
    RECT rc; GetClientRect(h, &rc); UINT dpi = GetDpiForWindow(h); auto S_ = [dpi](int v) { return MulDiv(v, (int)dpi, 96); };
    int pad = S_(12), bw = S_(96), bh = S_(32);
    MoveWindow(g_edit, pad, pad, rc.right - 2 * pad, rc.bottom - 3 * pad - bh, TRUE);
    MoveWindow(g_status, pad, rc.bottom - pad - bh, rc.right - 3 * pad - bw, bh, TRUE);
    MoveWindow(g_send, rc.right - pad - bw, rc.bottom - pad - bh, bw, bh, TRUE);
}
void Send() {
    int n = GetWindowTextLengthW(g_edit); if (n == 0) { SetWindowTextW(g_status, L"Write what went wrong first."); return; }
    ws text(n + 1, L'\0'); GetWindowTextW(g_edit, text.data(), n + 1); text.resize(n);
    EnableWindow(g_send, FALSE); SetWindowTextW(g_status, L"Sending…");
    ws info = Fmt(L"\r\n\r\n---\r\nDeskBar build: %s\r\nWindows: %s\r\nScreens: %s\r\nTheme: %s\r\n--- recent log ---\r\n", [] { wchar_t m[MAX_PATH]; GetModuleFileNameW(nullptr, m, MAX_PATH); std::string d; return ReadAll(m, d) ? Sha256HexOf(d).substr(0, 12) : ws(L"?"); }().c_str(), WindowsVersion().c_str(), MonSignature().c_str(), CurrentTheme().id);
    std::string crashes;   // what DeskBar, DeskDrawer and DeskTune wrote down when something went wrong (crash.txt / crash.log, stuck.txt), newest part
    for (auto& [name, file] : CrashFiles()) { std::string d; if (ReadAll(file, d) && !d.empty()) crashes += "\r\n--- " + Narrow(name) + " ---\r\n" + (d.size() > 4000 ? d.substr(d.size() - 4000) : d); }
    std::string body = std::string(kFormEntry) + "=" + UrlEncode(Safe(Narrow(text), Narrow(info) + LogTail(12000) + crashes));
    HWND w = g_wnd;
    std::thread([body, w] { bool ok = Post(body); Log(L"bug report: %s", ok ? L"sent" : L"FAILED"); PostMessageW(w, WM_SENT, ok, 0); }).detach();
}
LRESULT CALLBACK Proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    switch (m) {
    case WM_CREATE: {
        UINT dpi = GetDpiForWindow(h);
        g_font = CreateFontW(-MulDiv(10, (int)dpi, 72), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
        g_edit = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"", WS_CHILD | WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN, 0, 0, 10, 10, h, (HMENU)1, g_inst, nullptr);
        g_status = CreateWindowExW(0, L"STATIC", L"What went wrong, and what were you doing? DeskBar adds its recent log, so Claude can see what happened.", WS_CHILD | WS_VISIBLE | SS_LEFT, 0, 0, 10, 10, h, (HMENU)2, g_inst, nullptr);
        g_send = CreateWindowExW(0, L"BUTTON", L"Send", WS_CHILD | WS_VISIBLE | BS_DEFPUSHBUTTON, 0, 0, 10, 10, h, (HMENU)3, g_inst, nullptr);
        for (HWND c : {g_edit, g_status, g_send}) SendMessageW(c, WM_SETFONT, (WPARAM)g_font, TRUE);
        SendMessageW(g_edit, EM_SETLIMITTEXT, 20000, 0);
        Layout(h); SetFocus(g_edit); return 0; }
    case WM_SIZE: Layout(h); return 0;
    case WM_COMMAND: if (LOWORD(w) == 3) Send(); return 0;
    case WM_SENT:
        EnableWindow(g_send, TRUE);
        if (w) { SetWindowTextW(g_edit, L""); SetWindowTextW(g_status, L"Sent. Thank you! Write another, or close this window."); }
        else SetWindowTextW(g_status, L"Couldn't send (no internet?). Your text is still here: try again in a moment.");
        return 0;
    case WM_CTLCOLORSTATIC: SetBkMode((HDC)w, TRANSPARENT); return (LRESULT)GetSysColorBrush(COLOR_WINDOW);
    case WM_DESTROY: g_wnd = nullptr; if (g_font) { DeleteObject(g_font); g_font = nullptr; } return 0;
    }
    return DefWindowProcW(h, m, w, l);
}
}

// The newest crash entry after `seen` and not before `cutoff` (both "yyyy-MM-dd HH:mm:ss", which sort as text). Lines that start an entry:
// "<time>  DeskBar ..." in crash.txt, "<time> fatal" in the two crash.logs.
CrashSeen CrashNewest(const ws& seen, const ws& cutoff) {
    CrashSeen best; auto files = CrashFiles();
    for (size_t k = 0; k < files.size(); k++) {
        if (k == 1) continue;   // stuck.txt: freezes, already in crash.txt when the watchdog had to restart DeskBar
        std::string d; if (!ReadAll(files[k].second, d)) continue;
        const wchar_t* app = k == 0 ? L"DeskBar" : k == 2 ? L"DeskDrawer" : L"DeskTune";
        for (auto& line : Split(Widen(d), L'\n')) {
            if (line.size() < 20 || line[4] != L'-' || line[7] != L'-' || line[10] != L' ' || line[13] != L':' || line[16] != L':') continue;
            ws when = line.substr(0, 19), rest = Trim(line.substr(19));
            if (k == 0 ? !StartsI(rest, L"DeskBar") : !StartsI(rest, L"fatal")) continue;
            if (when > seen && when >= cutoff && when > best.when) best = {app, when};
        }
    }
    return best;
}
// At most once per crash, and only where reports are switched on: the Report a bug window, filled in and not in the way (it doesn't take the keyboard).
bool CrashReportCheck() {
    ws seenFile = DataPath(L"crash-seen.txt"); std::string seen; ReadAll(seenFile, seen); seen = Narrow(Trim(Widen(seen)));
    SYSTEMTIME st; GetLocalTime(&st); FILETIME ft; SystemTimeToFileTime(&st, &ft); ULARGE_INTEGER u{ft.dwLowDateTime, ft.dwHighDateTime}; u.QuadPart -= 2ULL * 24 * 3600 * 10000000; ft = {u.LowPart, u.HighPart}; FileTimeToSystemTime(&ft, &st);
    ws cutoff = Fmt(L"%04d-%02d-%02d %02d:%02d:%02d", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);   // older than 2 days: not worth a window
    CrashSeen c = CrashNewest(Widen(seen), cutoff); if (c.app.empty()) return false;
    WriteAtomic(seenFile, Narrow(c.when)); Log(L"crash report: %s crashed at %s%s", c.app.c_str(), c.when.c_str(), BugReportsOn() ? L", offering Report a bug" : L"");
    if (!BugReportsOn()) return false;
    OpenBugReport(c.app + L" closed by itself at " + c.when.substr(11, 5) + L" on " + c.when.substr(0, 10) + L".\r\nWhat I was doing: ",
        c.app + L" had a problem and was restarted. Press Send to tell Claude (the details are added for you), or just close this window.", false);
    return true;
}

int BugSendTest(const ws& text) { return Post(std::string(kFormEntry) + "=" + UrlEncode(Safe(Narrow(text), ""))) ? 0 : 1; }

bool BugReportsOn() { return S.bugReports && *kFormPost && *kFormEntry; }

void OpenBugReport(const ws& prefill, const ws& status, bool activate) {
    if (g_wnd) { ShowWindow(g_wnd, SW_RESTORE); if (activate) SetForegroundWindow(g_wnd); return; }
    static bool reg = false;
    if (!reg) { WNDCLASSW wc{}; wc.lpfnWndProc = Proc; wc.hInstance = g_inst; wc.lpszClassName = L"DeskBarBugReport"; wc.hCursor = LoadCursorW(nullptr, IDC_ARROW); wc.hbrBackground = GetSysColorBrush(COLOR_WINDOW);
        wc.hIcon = LoadIconW(g_inst, MAKEINTRESOURCEW(1)); RegisterClassW(&wc); reg = true; }
    POINT p; GetCursorPos(&p); HMONITOR mon = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST); MONITORINFO mi{sizeof mi}; GetMonitorInfoW(mon, &mi);
    UINT dx = 96, dy = 96; GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, &dx, &dy); int w = MulDiv(560, dx, 96), hgt = MulDiv(420, dx, 96);
    g_wnd = CreateWindowExW(0, L"DeskBarBugReport", L"Report a bug to Claude", WS_OVERLAPPEDWINDOW, mi.rcWork.left + (mi.rcWork.right - mi.rcWork.left - w) / 2, mi.rcWork.top + (mi.rcWork.bottom - mi.rcWork.top - hgt) / 2, w, hgt, nullptr, nullptr, g_inst, nullptr);
    if (!g_wnd) return;
    if (!prefill.empty()) { SetWindowTextW(g_edit, prefill.c_str()); int n = GetWindowTextLengthW(g_edit); SendMessageW(g_edit, EM_SETSEL, n, n); }
    if (!status.empty()) SetWindowTextW(g_status, status.c_str());
    ShowWindow(g_wnd, activate ? SW_SHOW : SW_SHOWNOACTIVATE); if (activate) SetForegroundWindow(g_wnd);
}
