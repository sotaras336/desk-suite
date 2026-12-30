#pragma once
#include "flyout.h"
#include "widgets.h"

struct QuickPanel : Flyout {
    View *pages = nullptr, *main = nullptr; Scroll* detail = nullptr; View* page = nullptr; View* foot = nullptr;
    QuickPanel();
    void ShowDetail(View* p, bool ownHeight = false);
    void Back();
    bool OnEsc() override { if (page) { Back(); return true; } return false; }
    void OnClose() override;
    void OnSysChange() override;
    void OnOpen() override;
    ws openPage;   // QuickOpenPage: build this detail page before the panel is shown, so it never shows the main page first
    // main page
    void Refresh();
    void BuildBrightness();
    void MoreRead(); void MoreShow();   // the VPN and Focus tiles
    struct Impl; Impl* d = nullptr;
};
View* PageHeader(View* parent, const ws& title, std::function<void()> back, Toggle** toggle = nullptr);
View* MakeWifiPage(QuickPanel* q);
extern ws g_wifiPreview;                              // dev: --wifipreview connecting|done|failed opens the Wi-Fi page already showing that card
View* MakeBtPage(QuickPanel* q);
View* MakeSoundPage(QuickPanel* q);
View* MakeThemePage(QuickPanel* q, bool deskMode = false);   // deskMode: DeskMode's own colour
View* MakeDisplayPage(QuickPanel* q);
View* MakeProjectPage(QuickPanel* q); View* MakeVpnPage(QuickPanel* q); View* MakeFocusPage(QuickPanel* q);   // quickmore.cpp
void QuickMoreTick(View* page);                        // an open VPN, Focus or Project page follows Windows
void DeskModePageTick(View* page);                     // the open DeskMode page follows the charger and monitors
View* MakeDeskModeSettings(QuickPanel* q);
View* MakeDeskModeRates(QuickPanel* q);
void MirrorSet(const ws& deviceId, bool on);          // "Also play" (mirror.cpp)
bool MirrorIsOn(const ws& deviceId);
void MirrorSetLag(int ms);                            // "Also play": how late Bluetooth is, set by ear
