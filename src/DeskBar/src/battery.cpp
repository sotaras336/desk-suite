#include "pch.h"
#include "app.h"
#include <powrprof.h>
#include <unknwn.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Notifications.h>
#include <winrt/Windows.UI.Notifications.Management.h>
#include <winrt/Windows.Data.Xml.Dom.h>

// Power: Windows tells DeskBar when the charger comes or goes and when the battery's percent changes (no polling). DeskMode's "go easy when
// unplugged" hangs off the first (displaymode.cpp), the 80% / 20% reminders off both.

using namespace winrt::Windows::UI::Notifications;

namespace {
const GUID kSource = {0x5D3E9A59, 0xE9D5, 0x4B00, {0xA6, 0xBD, 0xFF, 0x34, 0xFF, 0x51, 0x65, 0x48}};    // GUID_ACDC_POWER_SOURCE
const GUID kPercent = {0xA7AD8041, 0xB45A, 0x4CAE, {0x87, 0xA3, 0xEE, 0xCB, 0xB4, 0x68, 0xA9, 0xE1}};   // GUID_BATTERY_PERCENTAGE_REMAINING
const wchar_t* kAumid = L"DeskSuite.DeskBar";   // the name the notifications are sent under (registered before the first one; the uninstaller takes it out)
int g_pct = -1, g_ac = -1, g_said = 0;          // UI thread only
int g_seen = -1;                                // the power source when the reminders were last looked at (-1: not yet)

void Toast(const ws& title, const ws& body, bool quiet) {
    ToastShow(L"<toast><visual><binding template='ToastGeneric'><text/><text/></binding></visual></toast>", title, body, L"battery", quiet);
}
template<class F> void Off(F f) {   // the notification calls block
    std::thread([f] {
        try { winrt::init_apartment(winrt::apartment_type::multi_threaded); f(); }
        catch (winrt::hresult_error const& e) { Log(L"battery: the notification call failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); }
    }).detach();
}
void Remind(int which, int pct) {
    ws title = Fmt(which == 1 ? L"Battery at %d%%: unplug the charger" : L"Battery at %d%%: plug the charger in", pct);
    Log(L"battery: reminder: %s", title.c_str());
    Off([title] { Toast(title, L"Keeping it between 20% and 80% is easier on the battery.", false); });
}
void Forget() { Off([] { ToastRemove(L"battery"); }); }   // an old reminder is answered, or no longer wanted
void Check() {
    if (!S.battRemind) { g_said = 0; g_seen = -1; return; }
    if (g_pct < 0 || g_pct > 100 || g_ac < 0) return;   // not reported yet, or unknown
    SYSTEM_POWER_STATUS ps{}; if (GetSystemPowerStatus(&ps) && (ps.BatteryFlag & 128)) return;   // a PC with no battery
    bool moved = g_ac != g_seen; g_seen = g_ac;   // the charger came or went (or DeskBar just started)
    if (int w = BatteryNudge(g_pct, g_ac == 1, g_said)) Remind(w, g_pct);   // replaces the old one
    else if (moved) Forget();
}
ULONG CALLBACK OnPower(PVOID, ULONG type, PVOID data) {   // on a Windows thread-pool thread
    auto* p = (POWERBROADCAST_SETTING*)data;
    if (type != PBT_POWERSETTINGCHANGE || !p || p->DataLength < sizeof(DWORD)) return 0;
    DWORD v = *(const DWORD*)p->Data; bool source = IsEqualGUID(p->PowerSetting, kSource) != 0;
    UiPost([source, v] {
        if (source) { g_ac = v == 0; SysPoke(); DeskModeOnPower(g_ac == 1); } else g_pct = (int)v;
        Check();
    });
    return 0;
}
}

// A notification under DeskBar's name. xml has two empty <text/> for the title and body; one per tag stays in the list, the newest.
// quiet: into the notification list only, no popup and no sound (the self-tests).
void ToastShow(const ws& xml, const ws& title, const ws& body, const wchar_t* tag, bool quiet) {
    ws key = ws(L"Software\\Classes\\AppUserModelId\\") + kAumid;
    RegSetKeyValueW(HKEY_CURRENT_USER, key.c_str(), L"DisplayName", REG_SZ, L"DeskBar", 8 * sizeof(wchar_t));
    winrt::Windows::Data::Xml::Dom::XmlDocument x; x.LoadXml(xml);
    auto t = x.GetElementsByTagName(L"text"); t.Item(0).InnerText(title); t.Item(1).InnerText(body);
    ToastNotification n(x); n.Tag(tag); n.Group(tag); n.SuppressPopup(quiet);
    ToastNotificationManager::CreateToastNotifier(kAumid).Show(n);
}
void ToastRemove(const wchar_t* tag) { ToastNotificationManager::History().Remove(tag, tag, kAumid); }

// Once per crossing: 1 = say "unplug" (80% or more on the charger), 2 = say "plug in" (20% or less on battery), 0 = nothing. `said` remembers
// what was told; the level has to move back a few percent before the same one is told again.
int BatteryNudge(int pct, bool ac, int& said) {
    if (pct < 78) said &= ~1;
    if (pct > 22) said &= ~2;
    if (ac && pct >= 80 && !(said & 1)) { said |= 1; return 1; }
    if (!ac && pct <= 20 && !(said & 2)) { said |= 2; return 2; }
    return 0;
}
void BatteryRemindChanged() { g_said = 0; g_seen = -1; if (!S.battRemind) Forget(); Check(); }   // the switch was just turned: look now
void PowerWatchStart() {
    static DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS to{OnPower, nullptr}; static HPOWERNOTIFY a, b;   // held for DeskBar's whole life; each reports the present value at once
    DWORD ra = PowerSettingRegisterNotification(&kSource, DEVICE_NOTIFY_CALLBACK, &to, &a), rb = PowerSettingRegisterNotification(&kPercent, DEVICE_NOTIFY_CALLBACK, &to, &b);
    if (ra || rb) Log(L"battery: Windows refused the power notifications (%lu, %lu)", ra, rb);
}

// The notification really lands in Windows' list (no popup), and is taken out again.
bool BatteryToastSelfTest(ws& detail) {
    if (!GetEnvironmentVariableW(L"DB3_TOAST_TEST", nullptr, 0)) { detail = L"skipped, not run (DB3_TOAST_TEST=1 runs it)"; return true; }   // opt-in: it touches the user's notification list
    std::thread([&detail] {
        try {
            winrt::init_apartment(winrt::apartment_type::multi_threaded);
            auto l = Management::UserNotificationListener::Current();
            if (l.RequestAccessAsync().get() != Management::UserNotificationListenerAccessStatus::Allowed) { detail = L"skip"; return; }
            Toast(L"DB3SELFTEST battery", L"test", true);
            auto find = [&] { uint32_t id = 0; for (auto un : l.GetNotificationsAsync(NotificationKinds::Toast).get()) try { for (auto t : un.Notification().Visual().GetBinding(KnownNotificationBindings::ToastGeneric()).GetTextElements()) if (t.Text() == L"DB3SELFTEST battery") id = un.Id(); } catch (...) {} return id; };
            uint32_t id = 0; for (int i = 0; i < 20 && !id; i++) { Sleep(150); id = find(); }
            if (!id) { detail = L"sent, not in the list"; return; }
            l.RemoveNotification(id); detail = L"ok";
        } catch (winrt::hresult_error const& e) { detail = Fmt(L"failed 0x%08X %s", (unsigned)e.code().value, e.message().c_str()); }
    }).join();
    return detail == L"ok" || detail == L"skip";
}
