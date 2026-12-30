#include "pch.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <wlanapi.h>
#include <bluetoothapis.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Devices.Bluetooth.h>
#include "netpages.h"
#pragma comment(lib, "ws2_32.lib")

// What the Wi-Fi and Bluetooth pages show and change. Reads run on the page's workers; nothing here logs a network or device name or a password.
namespace {
struct Wlan {   // one short-lived handle per call: the pages' workers never share state with the bar's Wi-Fi engine (wlan.cpp)
    HANDLE h = nullptr; GUID id{}; bool ok = false;
    Wlan() {
        DWORD ver = 0; if (WlanOpenHandle(2, nullptr, &ver, &h) != ERROR_SUCCESS) { h = nullptr; return; }
        PWLAN_INTERFACE_INFO_LIST l = nullptr; if (WlanEnumInterfaces(h, nullptr, &l) != ERROR_SUCCESS || !l) return;
        for (DWORD i = 0; i < l->dwNumberOfItems && !ok; i++) if (l->InterfaceInfo[i].isState == wlan_interface_state_connected) { id = l->InterfaceInfo[i].InterfaceGuid; ok = true; }
        if (!ok && l->dwNumberOfItems) { id = l->InterfaceInfo[0].InterfaceGuid; ok = true; }
        WlanFreeMemory(l);
    }
    ~Wlan() { if (h) WlanCloseHandle(h, nullptr); }
    // the profile's XML; flags in/out as WlanGetProfile defines them
    ws Profile(const ws& name, DWORD& flags, DWORD& access) {
        LPWSTR x = nullptr; access = 0; if (WlanGetProfile(h, &id, name.c_str(), nullptr, &x, &flags, &access) != ERROR_SUCCESS || !x) return {};
        ws out = x; SecureZeroMemory(x, wcslen(x) * sizeof(wchar_t)); WlanFreeMemory(x); return out;
    }
};
ws SecurityName(DOT11_AUTH_ALGORITHM a) {
    switch ((int)a) {
    case DOT11_AUTH_ALGO_80211_OPEN: return L"Open";
    case DOT11_AUTH_ALGO_80211_SHARED_KEY: return L"WEP";
    case DOT11_AUTH_ALGO_WPA: case DOT11_AUTH_ALGO_WPA_PSK: return L"WPA";
    case DOT11_AUTH_ALGO_RSNA: return L"WPA2 Enterprise";
    case DOT11_AUTH_ALGO_RSNA_PSK: return L"WPA2";
    case 8: case 11: return L"WPA3 Enterprise";
    case 9: return L"WPA3";
    case 10: return L"Enhanced open";
    default: return L"Secured";
    }
}
ws Ip4(const SOCKET_ADDRESS& a) {
    wchar_t b[INET6_ADDRSTRLEN] = L"";
    if (!a.lpSockaddr) return {};
    if (a.lpSockaddr->sa_family == AF_INET) InetNtopW(AF_INET, &((sockaddr_in*)a.lpSockaddr)->sin_addr, b, INET6_ADDRSTRLEN);
    else if (a.lpSockaddr->sa_family == AF_INET6) InetNtopW(AF_INET6, &((sockaddr_in6*)a.lpSockaddr)->sin6_addr, b, INET6_ADDRSTRLEN);
    return b;
}
void ReadAdapter(const GUID& id, WifiLink& w) {
    wchar_t want[64]; StringFromGUID2(id, want, 64);
    ULONG size = 16384, r = ERROR_BUFFER_OVERFLOW; std::vector<BYTE> buf;
    for (int i = 0; i < 3 && r == ERROR_BUFFER_OVERFLOW; i++) { buf.resize(size); r = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_INCLUDE_GATEWAYS | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST, nullptr, (IP_ADAPTER_ADDRESSES*)buf.data(), &size); }
    if (r != ERROR_SUCCESS) return;
    for (auto* a = (IP_ADAPTER_ADDRESSES*)buf.data(); a; a = a->Next) {
        if (!EqI(Widen(a->AdapterName), want)) continue;
        for (ULONG i = 0; i < a->PhysicalAddressLength; i++) w.mac += Fmt(i ? L":%02X" : L"%02X", a->PhysicalAddress[i]);
        for (auto* u = a->FirstUnicastAddress; u; u = u->Next) if (u->Address.lpSockaddr->sa_family == AF_INET) { w.ip = Ip4(u->Address); break; }
        for (auto* g = a->FirstGatewayAddress; g; g = g->Next) { if (w.gateway.empty() || g->Address.lpSockaddr->sa_family == AF_INET) w.gateway = Ip4(g->Address); if (g->Address.lpSockaddr->sa_family == AF_INET) break; }
        int n = 0; for (auto* d = a->FirstDnsServerAddress; d && n < 2; d = d->Next) { ws s = Ip4(d->Address); if (s.empty() || StartsI(s, L"fec0:")) continue; w.dns += (w.dns.empty() ? L"" : L", ") + s; n++; }
    }
}
WifiLink ReadLink() {
    WifiLink w; Wlan wl; if (!wl.ok) return w;
    DWORD sz = 0; PWLAN_CONNECTION_ATTRIBUTES a = nullptr;
    if (WlanQueryInterface(wl.h, &wl.id, wlan_intf_opcode_current_connection, nullptr, &sz, (PVOID*)&a, nullptr) != ERROR_SUCCESS || !a) return w;
    if (a->isState == wlan_interface_state_connected) {
        auto& as = a->wlanAssociationAttributes; auto& s = as.dot11Ssid;
        w.connected = true; w.ssid = Widen(std::string((const char*)s.ucSSID, std::min<ULONG>(s.uSSIDLength, 32)));
        w.signal = (int)as.wlanSignalQuality; w.security = SecurityName(a->wlanSecurityAttributes.dot11AuthAlgorithm);
        if (as.ulRxRate || as.ulTxRate) w.speed = Fmt(L"%lu / %lu Mbps (receive / send)", as.ulRxRate / 1000, as.ulTxRate / 1000);
        PWLAN_BSS_LIST bss = nullptr;
        if (WlanGetNetworkBssList(wl.h, &wl.id, &s, dot11_BSS_type_infrastructure, a->wlanSecurityAttributes.bSecurityEnabled, nullptr, &bss) == ERROR_SUCCESS && bss) {
            for (DWORD i = 0; i < bss->dwNumberOfItems; i++) if (!memcmp(bss->wlanBssEntries[i].dot11Bssid, as.dot11Bssid, sizeof as.dot11Bssid)) { w.band = BandText(bss->wlanBssEntries[i].ulChCenterFrequency); break; }
            WlanFreeMemory(bss);
        }
    }
    WlanFreeMemory(a); ReadAdapter(wl.id, w); return w;
}
std::vector<WifiSaved> ReadSaved() {
    std::vector<WifiSaved> out; Wlan wl; if (!wl.ok) return out;
    PWLAN_PROFILE_INFO_LIST l = nullptr; if (WlanGetProfileList(wl.h, &wl.id, nullptr, &l) != ERROR_SUCCESS || !l) return out;
    for (DWORD i = 0; i < l->dwNumberOfItems; i++) {
        WifiSaved s; s.name = l->ProfileInfo[i].strProfileName; DWORD flags = 0, access = 0; ws xml = wl.Profile(s.name, flags, access);
        s.autoJoin = EqI(ProfileTag(xml, L"connectionMode"), L"auto"); s.open = EqI(ProfileTag(xml, L"authentication"), L"open");
        s.canChange = !xml.empty() && !(flags & WLAN_PROFILE_GROUP_POLICY) && (access & WLAN_WRITE_ACCESS) == WLAN_WRITE_ACCESS;
        out.push_back(s);
    }
    WlanFreeMemory(l); return out;
}
ws SetProfile(Wlan& wl, const ws& xml, DWORD flags, bool overwrite) {
    DWORD reason = 0, r = WlanSetProfile(wl.h, &wl.id, flags, xml.c_str(), nullptr, overwrite, nullptr, &reason);
    if (r == ERROR_SUCCESS) return {};
    Log(L"wifi profile save: error %lu, reason %lu", r, reason);
    if (r == ERROR_ACCESS_DENIED) return L"Windows only lets an administrator change this network.";
    if (r == ERROR_ALREADY_EXISTS) return L"This network is already saved.";
    return L"Windows did not accept it.";
}
ws SetAuto(ws name, bool autoJoin) {
    Wlan wl; if (!wl.ok) return L"No Wi-Fi adapter.";
    DWORD flags = 0, access = 0; ws xml = wl.Profile(name, flags, access); if (xml.empty()) return L"That network is no longer saved.";
    return SetProfile(wl, ProfileWithAuto(xml, autoJoin), flags & WLAN_PROFILE_USER, true);   // the saved key stays encrypted, exactly as Windows handed it out
}
std::pair<ws, ws> Password(ws name) {
    Wlan wl; if (!wl.ok) return {L"", L"No Wi-Fi adapter."};
    DWORD flags = WLAN_PROFILE_GET_PLAINTEXT_KEY, access = 0; ws xml = wl.Profile(name, flags, access);
    ws key, why;
    if (xml.empty()) why = L"That network is no longer saved.";
    else if (EqI(ProfileTag(xml, L"protected"), L"false")) key = ProfileTag(xml, L"keyMaterial");
    else if (!ProfileTag(xml, L"keyMaterial").empty()) why = L"Windows only shows this password to an administrator.";
    if (key.empty() && why.empty()) why = L"No password is saved for this network (it may use a sign-in instead).";
    SecureZeroMemory(xml.data(), xml.size() * sizeof(wchar_t));
    return {key, why};
}
ws AddHidden(HiddenNet n) {
    if (ws why = HiddenProblem(n); !why.empty()) return why;
    Wlan wl; if (!wl.ok) return L"No Wi-Fi adapter.";
    ws xml = HiddenProfileXml(n), out = SetProfile(wl, xml, 0, false);   // never over a saved network of the same name
    if (out.find(L"administrator") != ws::npos) out = SetProfile(wl, xml, WLAN_PROFILE_USER, false);
    SecureZeroMemory(xml.data(), xml.size() * sizeof(wchar_t)); return out;
}

std::vector<BtInfo> ReadBtInfo(std::vector<BtDev> devs) {
    // classic devices: Windows' own list (no radio inquiry, so it answers at once)
    std::map<ws, BLUETOOTH_DEVICE_INFO> known;
    BLUETOOTH_DEVICE_SEARCH_PARAMS p{sizeof p}; p.fReturnAuthenticated = p.fReturnRemembered = p.fReturnConnected = TRUE; p.fIssueInquiry = FALSE;
    BLUETOOTH_DEVICE_INFO di{sizeof di};
    if (auto f = BluetoothFindFirstDevice(&p, &di)) { do known[Fmt(L"%012llX", di.Address.ullLong)] = di; while (BluetoothFindNextDevice(f, &di)); BluetoothFindDeviceClose(f); }
    std::vector<BtInfo> out;
    for (auto& d : devs) {
        ws addr = BtAddressFromId(d.id); auto it = known.find(addr);
        unsigned long cod = it == known.end() ? 0 : it->second.ulClassofDevice; int cat = 0, sub = 0;
        if (it == known.end()) try {   // low energy only: the kind comes from the device's appearance
            winrt::init_apartment();
            auto dev = winrt::Windows::Devices::Bluetooth::BluetoothLEDevice::FromIdAsync(d.id).get();
            if (dev) { cat = dev.Appearance().Category(); sub = dev.Appearance().SubCategory(); }
        } catch (...) {}
        BtInfo i = BtKindOf(cod, cat, sub, d.name); i.id = d.id;
        for (size_t k = 0; k < addr.size(); k += 2) i.address += (k ? L":" : L"") + addr.substr(k, 2);
        if (it != known.end() && it->second.stLastUsed.wYear > 1700) {
            SYSTEMTIME st = it->second.stLastUsed, lt{}; if (!SystemTimeToTzSpecificLocalTime(nullptr, &st, &lt)) lt = st;
            wchar_t day[64] = L""; GetDateFormatEx(LOCALE_NAME_USER_DEFAULT, DATE_LONGDATE, &lt, nullptr, day, 64, nullptr); i.lastUsed = day;
        }
        out.push_back(i);
    }
    return out;
}
ws XmlText(const ws& s) {
    ws o; for (wchar_t c : s) switch (c) { case L'&': o += L"&amp;"; break; case L'<': o += L"&lt;"; break; case L'>': o += L"&gt;"; break; case L'"': o += L"&quot;"; break; case L'\'': o += L"&apos;"; break; default: o += c; }
    return o;
}
ws XmlPlain(ws s) {
    const std::pair<const wchar_t*, const wchar_t*> e[] = {{L"&lt;", L"<"}, {L"&gt;", L">"}, {L"&quot;", L"\""}, {L"&apos;", L"'"}, {L"&amp;", L"&"}};
    for (auto& [from, to] : e) for (size_t i = s.find(from); i != ws::npos; i = s.find(from, i + 1)) s.replace(i, wcslen(from), to);
    return s;
}
}

ws ProfileTag(const ws& xml, const wchar_t* tag) {   // the text of the first <tag>...</tag>
    ws open = ws(L"<") + tag + L">", close = ws(L"</") + tag + L">";
    size_t a = xml.find(open); if (a == ws::npos) return {}; a += open.size(); size_t b = xml.find(close, a);
    return b == ws::npos ? ws() : XmlPlain(xml.substr(a, b - a));
}
ws ProfileWithAuto(ws xml, bool autoJoin) {
    size_t a = xml.find(L"<connectionMode>"), b = xml.find(L"</connectionMode>");
    if (a == ws::npos || b == ws::npos) return xml;
    a += 16; xml.replace(a, b - a, autoJoin ? L"auto" : L"manual");
    if (!autoJoin) {   // Windows refuses "switch to a better network" on a network you join by hand
        size_t s = xml.find(L"<autoSwitch>"), e = xml.find(L"</autoSwitch>");
        if (s != ws::npos && e != ws::npos) xml.erase(s, e + 13 - s);
    }
    return xml;
}
ws HiddenProblem(const HiddenNet& h) {
    if (h.name.empty()) return L"Type the network's name.";
    if (Narrow(h.name).size() > 32) return L"A network name is at most 32 characters.";
    if (!h.security) return {};
    if (h.pass.size() < 8) return L"A Wi-Fi password has at least 8 characters.";
    bool hex = h.pass.size() == 64 && std::all_of(h.pass.begin(), h.pass.end(), [](wchar_t c) { return iswxdigit(c) != 0; });
    if (h.pass.size() > 63 && !hex) return L"A Wi-Fi password has at most 63 characters.";
    return {};
}
ws HiddenProfileXml(const HiddenNet& h) {
    ws name = XmlText(h.name);
    ws x = L"<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><name>" + name + L"</name>"
        L"<SSIDConfig><SSID><name>" + name + L"</name></SSID><nonBroadcast>true</nonBroadcast></SSIDConfig><connectionType>ESS</connectionType>"
        L"<connectionMode>" + (h.autoJoin ? L"auto" : L"manual") + L"</connectionMode><MSM><security><authEncryption><authentication>"
        + (h.security == 0 ? L"open" : h.security == 2 ? L"WPA3SAE" : L"WPA2PSK") + L"</authentication><encryption>" + (h.security ? L"AES" : L"none") + L"</encryption><useOneX>false</useOneX></authEncryption>";
    if (h.security) x += ws(L"<sharedKey><keyType>") + (h.pass.size() == 64 ? L"networkKey" : L"passPhrase") + L"</keyType><protected>false</protected><keyMaterial>" + XmlText(h.pass) + L"</keyMaterial></sharedKey>";
    return x + L"</security></MSM></WLANProfile>";
}
ws BandText(unsigned long khz) {
    if (khz >= 2400000 && khz < 2500000) return L"2.4 GHz";
    if (khz >= 4900000 && khz < 5925000) return L"5 GHz";
    if (khz >= 5925000 && khz < 7125000) return L"6 GHz";
    return {};
}
// The kind of a device, from its classic "class of device" or its low-energy appearance.
BtInfo BtKindOf(unsigned long cod, int cat, int sub, const ws& name) {
    BtInfo i; auto set = [&](const wchar_t* kind, wchar_t glyph) { i.kind = kind; i.glyph = glyph; };
    int major = (cod >> 8) & 0x1F, minor = (cod >> 2) & 0x3F;
    ws n = Lower(name);
    switch (major) {
    case 1: set(L"Computer", 0xE7F8); break;
    case 2: set(L"Phone", 0xE8EA); break;
    case 4: i.audio = true;
        if (minor == 5 || minor == 7) set(L"Speaker", 0xE7F5); else if (minor == 8) set(L"Car audio", 0xE7F5); else set(L"Headset", 0xE7F6); break;
    case 5:
        if (minor & 0x10) set(L"Keyboard", 0xE765); else if (minor & 0x20) set(L"Mouse", 0xE962);
        else if ((minor & 0x0F) == 1 || (minor & 0x0F) == 2) set(L"Game controller", 0xE7FC); else if ((minor & 0x0F) == 7) set(L"Pen", 0xEDC6); else set(L"Input device", 0xE962); break;
    case 6: set(L"Printer or camera", 0xE749); break;
    case 7: set(L"Wearable", 0xE702); break;
    default:
        if (cat == 1) set(L"Phone", 0xE8EA);
        else if (cat == 2) set(L"Computer", 0xE7F8);
        else if (cat == 3) set(L"Watch", 0xE916);
        else if (cat == 15) { if (sub == 1) set(L"Keyboard", 0xE765); else if (sub == 2) set(L"Mouse", 0xE962); else if (sub == 3 || sub == 4) set(L"Game controller", 0xE7FC); else if (sub == 7) set(L"Pen", 0xEDC6); else set(L"Input device", 0xE962); }
        else if (cat == 33 || cat == 37) { i.audio = true; set(cat == 33 ? L"Speaker" : L"Headset", cat == 33 ? 0xE7F5 : 0xE7F6); }
        else if (n.find(L"pen") != ws::npos && n.find(L"open") == ws::npos) set(L"Pen", 0xEDC6);
        else set(L"Bluetooth device", 0xE702);
    }
    return i;
}

NetSource RealNetSource() {
    NetSource s;
    s.state = [] { return NetSnap(); }; s.lastScan = [] { return WifiLast(); }; s.btCached = [] { return BtCached(); };
    s.link = ReadLink; s.saved = ReadSaved; s.btInfo = ReadBtInfo; s.setAuto = SetAuto; s.password = Password; s.addHidden = AddHidden;
    s.setWifi = NetSetWifi; s.setBt = NetSetBt;
    s.scan = [](bool fresh, std::function<void(bool, std::vector<WifiNet>)> cb) { WifiScan(fresh, std::move(cb)); };
    s.connect = [](ws ssid, ws pass, ws user, bool usePass, std::function<void(ws)> cb) { WifiConnect(ssid, pass, user, usePass, std::move(cb)); };
    s.disconnect = WifiDisconnect;
    s.forget = [](ws name, std::function<void()> cb) { WifiForget(name, std::move(cb)); };
    s.btList = [](std::function<void(std::vector<BtDev>)> cb) { BtDevices(std::move(cb)); };
    s.btConnect = [](ws id, bool on, std::function<void(int)> cb) { BtConnectAudio(id, on, std::move(cb)); };
    s.btRemove = [](BtDev d, std::function<void(bool)> cb) { BtForget(d, std::move(cb)); };
    s.btFind = [](std::function<void(std::vector<BtDev>, bool)> cb) { BtFindNew(std::move(cb)); };
    s.btPair = [](ws id, std::function<void(int)> cb) { BtPair(id, std::move(cb)); };
    s.copy = [](ws t) { ClipboardSetText(t); };
    return s;
}
NetSource& Net() { static NetSource s = RealNetSource(); return s; }
