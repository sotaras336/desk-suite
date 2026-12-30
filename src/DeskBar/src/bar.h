#pragma once
#include "app.h"

struct Entry {                           // one task button's worth of data
    ws key, name, iconKey; bool pinned = false; PinInfo pin; std::vector<WinInfo> wins;
};

struct TaskBtn : View {
    Entry e; bool active = false, flashing = false, dragging = false, wasP = false; int wasBig = 0; float indW = 0, iconScale = 1, dragFrom = 0; int pinIndex = -1;
    UINT_PTR hoverTimer = 0; uint64_t launchedAt = 0;
    bool dot = false;   // a notification not yet seen (NotifDotsSync)
    TaskBtn();
    ~TaskBtn() override;
    void Update(const Entry& n, HWND fg);
    void Click(bool shift);
    void Menu();
    void Launch_();
    void CycleWindow(float dir);
    void PaintContent(Gfx& g) override;
    bool OnDown(float x, float y, bool touch) override;
    bool OnPressMove(float x, float y) override;
    void OnDrag(float x, float y) override;
    void OnUp(float x, float y) override;
    bool OnWheel(float d, float x, float y) override;
    PreviewReq Req(bool touch);
};

struct Bar : Wnd {
    HMONITOR hmon = nullptr; int idx = 0; RECT mon{}; bool hiddenFs = false, isMain = false; uint64_t created = 0;   // isMain: the bar on the primary screen
    View *left = nullptr, *right = nullptr, *startBtn = nullptr, *taskBtn = nullptr, *trayBox = nullptr, *overflowBtn = nullptr, *mediaBox = nullptr, *kbBtn = nullptr;
    Label *clockT = nullptr, *clockD = nullptr, *lang = nullptr, *battPct = nullptr; Glyph *gNet = nullptr, *gVol = nullptr, *gBattOutline = nullptr; BattGlyph* gBattFill = nullptr;
    View* statusBtn = nullptr, *clockBtn = nullptr, *langBtn = nullptr, *dmBtn = nullptr, *bellBtn = nullptr; Glyph* gBell = nullptr; View* bellDot = nullptr;
    Label *mTitle = nullptr, *mArtist = nullptr; Pic* mArt = nullptr; Glyph* mPlay = nullptr, *mNext = nullptr, *mPrev = nullptr;
    std::vector<TaskBtn*> btns; float swipeX = 0, swipeY = 0; bool swipeTouch = false;
    std::vector<std::pair<ws, View*>> widgetViews;   // webwidget.cpp: this bar's widget pills by id
    ws lastClock, lastMedia;
    Bar(HMONITOR m, int index);
    bool Init();
    RECT Target() const;
    void EnsurePlaced();
    void Sync(const std::vector<Entry>& es, HWND fg);
    void Tick();
    void UpdateStatus();
    void UpdateMedia();
    void VolumeWheel(float notches);
    LRESULT Proc(UINT m, WPARAM w, LPARAM l) override;
    int HeightPx() const { return BarHeightFor(scale); }
};

void WidgetsBuild(Bar* b, View* parent);  // webwidget.cpp: add this bar's widget pills (hidden unless switched on)
void BarsStart();                         // build bars for the current monitors
void BarsStop();
void BarsRedock();   // Explorer restarted: it forgot every appbar, so each bar registers again (bar.cpp)
void BarsTick();
void BarsSync();
void BarsRebuildIfMonitorsChanged();
Bar* BarOnMonitor(HMONITOR m);
Bar* BarHere();                           // the bar on the screen under the pointer (the main screen's if that one has none)
std::vector<Bar*> AllBars();
TaskBtn* FindBtn(const ws& key);
extern ws g_devScreen;                    // "surface" | "lg" | "all"

struct UsbDrive { ws name, letters, model; DWORD device; ULONGLONG free = 0, total = 0; DWORD slot = 0; };   // eject.cpp. slot: a card reader's slot, where only the card is released; 0 = eject the device
bool UsbEject(DWORD device, ws& blocker);
// What Windows is asked for a card, one volume per letter, in the order of Microsoft's own recipe (KB165721). Stand-ins in the self-test.
struct CardOps {
    std::function<HANDLE(wchar_t)> lock;   // the volume opened and locked, INVALID_HANDLE_VALUE while something is using it
    std::function<bool(HANDLE)> dismount, eject; std::function<void(HANDLE)> close; std::function<void()> wait;
};
bool CardRelease(const ws& letters, const CardOps& o);
bool CardEject(const ws& letters);   // the real one: a few seconds when busy, so not on the UI thread
void FreshWatch(DWORD mask, bool on);   // fileindex.cpp: lets go of (or takes back) the bar's own watch on these letters
// The drive list. Looking inside a drive can hang for seconds (the test PC's empty card reader: 5-24 s, 25 Dec), so the screen thread only ever reads what is
// already known: letters are listed on one worker, each letter's label and size on a thread of its own, never two at once for one letter.
// A removable letter is listed only once it has said it holds something: a card reader's empty slots are not drives. Same rule as DeskDrawer's sidebar.
// Empty = these three answers (the test PC's reader: D: "not ready" at once, E: "I/O error" after 5-15 s), or no answer yet. A card Windows can't read says
// something else and stays listed, so it can be ejected.
inline bool UsbNoMedium(DWORD error) { return error == ERROR_NOT_READY || error == ERROR_NO_MEDIA_IN_DRIVE || error == ERROR_IO_DEVICE || error == ERROR_WRONG_DISK; }
DWORD CardReadError(const wchar_t* path, ULONGLONG size);   // eject.cpp: one real read, past every cache. 0 = it answered, or we can't tell
struct UsbPart { wchar_t letter; DWORD device; ws product, model; bool removable = false; DWORD disk = 0; bool card = false; bool builtin = false; ws usbName; };   // builtin: a laptop's own card slot (not USB); usbName: what the USB device calls itself
// A card, from what Windows says, never from who made the reader: removable media that sits in a built-in slot, or behind a USB device with more than one
// disk (slots), or with one that calls itself a reader ("Card Reader", "SD/MMC"). A one-slot reader that says neither looks exactly like a stick and is
// ejected like one (the whole device): safe either way. DeskDrawer's Eject.cs has the same rule.
inline bool SaysReader(ws m) { for (auto& c : m) c = towlower(c); return m.find(L"reader") != ws::npos || m.find(L"sd/") != ws::npos; }
inline void MarkCards(std::vector<UsbPart>& v) {
    for (auto& p : v) p.card = p.removable && (p.builtin || SaysReader(p.model) || SaysReader(p.usbName) || std::any_of(v.begin(), v.end(), [&](const UsbPart& o) { return o.device == p.device && o.disk != p.disk; }));
}
struct UsbMedia { ws label; ULONGLONG free = 0, total = 0; DWORD error = 0; };   // error: why the label could not be read, 0 when it could
struct UsbList {
    std::function<std::vector<UsbPart>()> list; std::function<UsbMedia(wchar_t)> media;   // stand-ins in the self-test
    std::function<void()> changed;                                                       // called on a worker
    void Refresh();                     // returns at once
    void Gone(DWORD mask);              // Windows says what was in these letters has left (bit 0 = A:)
    void Ejected(DWORD mask);           // we released these cards: not listed, nor looked into (that could mount them again), until something arrives
    void Arrived(DWORD mask);
    std::vector<UsbDrive> Get();        // one entry per physical drive, with what is known now
private:
    void Look(wchar_t letter);
    std::mutex mu; bool listing = false, again = false; std::vector<UsbPart> parts;
    std::map<wchar_t, std::pair<DWORD, UsbMedia>> seen; std::set<wchar_t> busy, stale, gone, out;
};
UsbList& Usb();                         // the real one
void TrayStart(); void TrayStop(); void TrayKeepOnTop(); void TrayAnnounce(); void TrayPlace(const RECT& r); void TrayRefresh(); void TrayToggleOverflow(Bar* bar);
