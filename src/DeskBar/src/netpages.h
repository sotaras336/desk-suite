#pragma once
// Desk settings > Wi-Fi and Bluetooth. netpages.cpp draws the two pages; netinfo.cpp reads and changes things.
#include "app.h"

struct WifiLink { bool connected = false; ws ssid, security, band, speed, ip, gateway, dns, mac; int signal = 0; };
struct WifiSaved { ws name; bool autoJoin = false, canChange = false, open = false; };   // canChange: Windows lets this user edit the profile
struct BtInfo { ws id, kind, address, lastUsed; wchar_t glyph = 0xE702; bool audio = false; };   // audio: Connect / Disconnect work on it
struct HiddenNet { ws name, pass; int security = 1; bool autoJoin = true; };   // security: 0 none, 1 WPA2, 2 WPA3

// Everything the pages touch outside DeskBar goes through here, so the self-test can swap in pretend networks and devices
// and press every button without changing anything on the PC.
struct NetSource {
    // known already: answered at once, on the screen thread
    std::function<NetState()> state;
    std::function<std::vector<WifiNet>()> lastScan;
    std::function<std::vector<BtDev>()> btCached;
    // may take long: called on a worker
    std::function<WifiLink()> link;
    std::function<std::vector<WifiSaved>()> saved;
    std::function<std::vector<BtInfo>(std::vector<BtDev>)> btInfo;
    std::function<ws(ws name, bool autoJoin)> setAuto;                 // "" done, else what to tell the user
    std::function<std::pair<ws, ws>(ws name)> password;                // {password, ""} or {"", why not}
    std::function<ws(HiddenNet)> addHidden;                            // saves the profile; "" done
    // already asynchronous: the answer comes back on the screen thread
    std::function<void(bool)> setWifi, setBt;
    std::function<void(bool fresh, std::function<void(bool, std::vector<WifiNet>)>)> scan;
    std::function<void(ws ssid, ws pass, ws user, bool usePass, std::function<void(ws)>)> connect;
    std::function<void()> disconnect;
    std::function<void(ws, std::function<void()>)> forget;
    std::function<void(std::function<void(std::vector<BtDev>)>)> btList;
    std::function<void(ws, bool, std::function<void(int)>)> btConnect;
    std::function<void(BtDev, std::function<void(bool)>)> btRemove;
    std::function<void(std::function<void(std::vector<BtDev>, bool)>)> btFind;
    std::function<void(ws, std::function<void(int)>)> btPair;
    std::function<void(ws)> copy;
};
NetSource& Net();
NetSource RealNetSource();

// pure helpers (netinfo.cpp), checked by the self-test
ws ProfileTag(const ws& xml, const wchar_t* tag);
ws ProfileWithAuto(ws xml, bool autoJoin);
ws HiddenProblem(const HiddenNet& h);          // "" = fine, else what is wrong
ws HiddenProfileXml(const HiddenNet& h);
ws BandText(unsigned long centreKHz);
BtInfo BtKindOf(unsigned long classOfDevice, int leCategory, int leSubCategory, const ws& name);

void PageWifi(View* col);
void PageBluetooth(View* col);
bool NetPagesBusy(View* page);                 // joining or pairing right now: Settings must not close by itself
bool SettingsLeaveSelfTest(ws& detail);        // settingswin.cpp
bool NetPagesSelfTest(ws& detail);
void OpenNetSettings(bool bluetooth);          // settingswin.cpp: Desk settings on the Wi-Fi or Bluetooth page

// settingswin.cpp: the pieces its own pages are built from
namespace sw {
    View* Card(View* parent, const ws& title);
    View* RowBase(View* card, wchar_t glyph, const ws& title, const ws& desc);
    View* Btn(View* parent, const ws& text, wchar_t glyph, bool primary, std::function<void()> fn);
    View* Head(View* col, wchar_t glyph, const ws& title, const ws& sub);
    Label* Dim(View* parent, const ws& text, float size);
    void Sep(View* card);
    void Offscreen(bool on);                   // self-test only: the window is built off every screen and takes no focus
    Wnd* Window(); View* Page();               // self-test: the settings window and the page it shows
}
