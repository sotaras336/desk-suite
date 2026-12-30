#include "pch.h"
#include "app.h"
#include <unknwn.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Notifications.h>
#include <winrt/Windows.UI.Notifications.Management.h>

// The clock panel's timer and stopwatch, and the time Do not disturb goes off again. Everything is kept as wall-clock times in timer.txt, so a
// restart or a sleep loses nothing. The one-second check runs only while a timer or a Do not disturb time is waiting.

int64_t UnixMs() {
    FILETIME f; GetSystemTimeAsFileTime(&f); ULARGE_INTEGER u; u.LowPart = f.dwLowDateTime; u.HighPart = f.dwHighDateTime;
    return (int64_t)(u.QuadPart / 10000 - 11644473600000ULL);
}
void Timers::Start(int64_t ms, int64_t now) { len = ms; end = now + ms; left = 0; }
void Timers::Pause(int64_t now) { if (end) { left = std::max<int64_t>(end - now, 1); end = 0; } }
void Timers::Resume(int64_t now) { if (left) { end = now + left; left = 0; } }
void Timers::Reset() { end = left = 0; }
int64_t Timers::Left(int64_t now) const { return end ? std::max<int64_t>(end - now, 0) : left; }
void Timers::SwToggle(int64_t now) { if (swStart) { swSum += std::max<int64_t>(now - swStart, 0); swStart = 0; } else swStart = now; }
void Timers::SwReset() { swStart = swSum = 0; }
int64_t Timers::SwElapsed(int64_t now) const { return swSum + (swStart ? std::max<int64_t>(now - swStart, 0) : 0); }
std::string Timers::Text() const {
    char b[160]; sprintf_s(b, "%lld %lld %lld %lld %lld %lld", end, len, left, swStart, swSum, dndOff); return b;
}
Timers Timers::Parse(const std::string& s) {
    Timers t; if (sscanf_s(s.c_str(), "%lld %lld %lld %lld %lld %lld", &t.end, &t.len, &t.left, &t.swStart, &t.swSum, &t.dndOff) != 6) return {};
    for (int64_t v : {t.end, t.len, t.left, t.swStart, t.swSum, t.dndOff}) if (v < 0 || v > 100000000000000LL) return {};   // a damaged file: nothing, not nonsense
    return t;
}
// "25" = minutes, "1:30" = minutes and seconds, "1:00:00" = hours. 0 = not a length (or over 99 hours).
int64_t ParseDuration(const ws& typed) {
    ws s = Trim(typed); if (s.empty()) return 0;
    int64_t part[3]{}; int n = 0, digits = 0;
    for (wchar_t c : s) {
        if (c >= L'0' && c <= L'9') { part[n] = part[n] * 10 + (c - L'0'); if (++digits > 5) return 0; }
        else if (c == L':' && digits && n < 2) { n++; digits = 0; }
        else return 0;
    }
    if (!digits) return 0;
    int64_t sec = n == 0 ? part[0] * 60 : n == 1 ? part[0] * 60 + part[1] : part[0] * 3600 + part[1] * 60 + part[2];
    return sec > 0 && sec < 100 * 3600 ? sec * 1000 : 0;
}
ws DurationText(int64_t ms) {
    int64_t s = ms / 1000;
    return s >= 3600 ? Fmt(L"%d:%02d:%02d", (int)(s / 3600), (int)(s % 3600 / 60), (int)(s % 60)) : Fmt(L"%d:%02d", (int)(s / 60), (int)(s % 60));
}
ws TimeOfDay(int64_t unixMs) {
    ULARGE_INTEGER u; u.QuadPart = (ULONGLONG)(unixMs + 11644473600000LL) * 10000; FILETIME f{u.LowPart, u.HighPart}, lf; SYSTEMTIME st;
    FileTimeToLocalFileTime(&f, &lf); FileTimeToSystemTime(&lf, &st);
    wchar_t b[32] = {}; GetTimeFormatEx(LOCALE_NAME_USER_DEFAULT, TIME_NOSECONDS, &st, nullptr, b, 32); return b;
}

namespace {
Timers g_t; UINT_PTR g_tick = 0;
// An alarm notification stays up and rings until dismissed, and Windows lets alarms through Do not disturb. Late (the PC was off or asleep): an ordinary one.
ws TimerXml(bool ring) {
    ws x = ring ? L"<toast scenario='alarm'>" : L"<toast>";
    x += L"<visual><binding template='ToastGeneric'><text/><text/></binding></visual>";
    if (ring) x += L"<actions><action activationType='system' arguments='dismiss' content=''/></actions><audio src='ms-winsoundevent:Notification.Looping.Alarm' loop='true'/>";
    return x + L"</toast>";
}
void Finished(int64_t len, int64_t end, int64_t late) {
    ws title = L"Timer finished", body = DurationText(len) + L" timer, ended at " + TimeOfDay(end);
    Log(L"timer: finished (%s, %lld ms late)", DurationText(len).c_str(), late);
    bool ring = late < 5 * 60000;
    std::thread([title, body, ring] {
        try { winrt::init_apartment(winrt::apartment_type::multi_threaded); ToastShow(TimerXml(ring), title, body, L"timer", false); }
        catch (winrt::hresult_error const& e) { Log(L"timer: the notification failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); MessageBeep(MB_ICONEXCLAMATION); }
    }).detach();
}
void Save() { WriteAtomic(DataPath(L"timer.txt"), g_t.Text()); }
void Check() {
    int64_t now = UnixMs(); bool changed = false;
    if (g_t.end && now >= g_t.end) { Finished(g_t.len, g_t.end, now - g_t.end); g_t.Reset(); changed = true; }
    if (g_t.dndOff && now >= g_t.dndOff) { g_t.dndOff = 0; DndTimeUp(); changed = true; }
    static int ticks = 0; if (g_t.dndOff && ++ticks % 5 == 0) DndWatch();
    if (changed) Save();
    // the next look: in a second, or right at the timer's end if that is sooner, so it rings on time
    if (g_tick) { UiKillTimer(g_tick); g_tick = 0; }
    if (g_t.end || g_t.dndOff) g_tick = UiTimer(g_t.end ? (UINT)std::clamp<int64_t>(g_t.end - now, 1, 1000) : 1000, [] { Check(); });
}
}

Timers& TimersState() { return g_t; }
void TimersChanged() { Save(); Check(); }
void TimersStart() { std::string s; if (ReadAll(DataPath(L"timer.txt"), s)) g_t = Timers::Parse(s); Check(); }

bool TimersSelfTest(ws& detail) {
    ws bad; auto expect = [&](bool ok, const wchar_t* what) { if (!ok && bad.empty()) bad = what; };
    Timers t; t.Start(60000, 1000); expect(t.Left(1000) == 60000 && t.Left(31000) == 30000 && t.Left(99000) == 0, L"counts down");
    t.Pause(31000); expect(!t.end && t.Left(500000) == 30000, L"pause holds"); t.Resume(100000); expect(t.end == 130000, L"resume"); t.Reset(); expect(!t.end && !t.left, L"reset");
    t.SwToggle(1000); t.SwToggle(4000); t.SwToggle(10000); expect(t.SwElapsed(12000) == 5000, L"stopwatch adds up"); t.SwReset(); expect(!t.SwElapsed(20000), L"stopwatch reset");
    t.Start(90000, 5000); t.SwToggle(7000); t.dndOff = 123; Timers r = Timers::Parse(t.Text()); expect(r.end == t.end && r.len == 90000 && r.swStart == 7000 && r.dndOff == 123 && !Timers::Parse("junk").end, L"survives a restart");
    expect(!Timers::Parse("0 60000 9223372036854775000 0 0 0").left && !Timers::Parse("-5 60000 0 0 0 0").end, L"a damaged file");
    expect(ParseDuration(L"25") == 1500000 && ParseDuration(L" 1:30 ") == 90000 && ParseDuration(L"1:00:00") == 3600000 && !ParseDuration(L"") && !ParseDuration(L"0") && !ParseDuration(L"a5")
           && !ParseDuration(L"5:") && !ParseDuration(L":5") && !ParseDuration(L"1:2:3:4") && !ParseDuration(L"999999999"), L"typed lengths");
    expect(DurationText(59000) == L"0:59" && DurationText(3723000) == L"1:02:03", L"length text");
    // the two notifications are accepted by Windows: put into the list without a popup or a sound, then taken out again
    ws err; std::thread([&err] {
        try {
            winrt::init_apartment(winrt::apartment_type::multi_threaded);
            for (bool ring : {true, false}) { ToastShow(TimerXml(ring), L"DB3SELFTEST timer", L"test", L"timer-test", true); Sleep(300); }
            ToastRemove(L"timer-test");
        } catch (winrt::hresult_error const& e) { err = Fmt(L"notification 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); }
    }).join();
    expect(err.empty(), err.c_str());
    detail = bad; return bad.empty();
}
