#pragma once
// Cross-module declarations for DeskBar3. Everything here runs in the taskbar process unless noted.
#include "ui.h"

// ---------- process-wide names (distinct from DeskBar2's "DeskBar3.*" so both can coexist while testing) ----------
#define N_INSTANCE L"DB3.Instance"
#define N_HOOKS L"DB3.Hooks"
#define N_WINKEY L"DB3.WinKey"
#define N_CLIPKEY L"DB3.ClipKey"   // Win+V: the input helper asks for the clipboard history
#define N_NUMKEY L"DB3.NumKey"   // Win+1..9 (+ index 0-8, 9-17 with Shift)
#define N_NOTIFKEY L"DB3.NotifKey"   // Win+N: the input helper asks for the notifications centre
#define N_SNAPKEY L"DB3.SnapKey"   // Win+Z: the snap layout picker
#define N_READY L"DB3.Ready"
#define N_TYPEAHEAD L"DB3.TypeAhead"
#define N_TYPEAHEAD_LOCK L"DB3.TypeAheadLock"
#ifdef PINK
#define N_TASK L"DeskBar3Pink"
#else
#define N_TASK L"DeskBar3"
#endif

// Calls into undocumented Windows interfaces (hardcoded vtable slots) go through this: if a Windows update moves a slot the call fails with
// E_FAIL instead of an access violation that takes the whole taskbar down. (No objects with destructors allowed in here: __try.)
template <class F> HRESULT SehCall(F&& f) { __try { return f(); } __except (EXCEPTION_EXECUTE_HANDLER) { return E_FAIL; } }

extern bool g_quiet;                     // --selftest: every Wnd is invisible and click-through, nothing shows on the real screen
extern bool g_dev;                       // dev copy: bars at the top, nothing hidden, no input hooks
extern HINSTANCE g_inst;

// ---------- monitors / shell ----------
struct Mon { HMONITOR h; RECT bounds, work; float scale; ws device; bool primary; };
std::vector<Mon> Monitors();             // ordered left to right
ws MonSignature();
// Screen geometry with no window calls, so the self-test can try it on pretend layouts (mixed scaling, screens added / removed, a second screen left of or above the main one)
ws MonSignatureOf(const std::vector<Mon>& mons);                          // shellx.cpp: changes whenever a screen is added, removed, moved, rescaled or made the main one
int BarHeightFor(float scale);                                            // bar.cpp: the bar's height in that screen's pixels
RECT BarRectOn(const RECT& monitor, float scale, bool top);               // bar.cpp: where the bar goes on a screen
RECT BarWorkAreaOn(const RECT& monitor, float scale);                     // bar.cpp: the work area the bar leaves for maximized windows
int MainMonIndex(const std::vector<Mon>& mons);                           // bar.cpp: which of these screens is the main (primary) one
RECT SettingsRectOn(const RECT& work, float scale);                       // settingswin.cpp: the settings window's first place and size on a screen
RECT FlyoutRectOn(const RECT& work, const RECT& monitor, float scale, float widthDip, float heightDip, bool anchorRight, float* maxHDip = nullptr);   // flyout.cpp: Start / Quick Settings on a screen
bool BugReportsOn(); void OpenBugReport(const ws& prefill = {}, const ws& status = {}, bool activate = true); int BugSendTest(const ws& text);   // bugreport.cpp
struct CrashSeen { ws app, when; };   // the newest crash not offered yet (empty app = none)
CrashSeen CrashNewest(const ws& seen, const ws& cutoff); bool CrashReportCheck();   // bugreport.cpp: after a crash of DeskBar, DeskDrawer or DeskTune, offer Report a bug once
void WriteCrashReport(EXCEPTION_POINTERS* e);   // watchdog.cpp: crash.txt
bool IsFullscreenOn(const RECT& monBounds, ws* who = nullptr, bool barHidden = false);   // who: class, title and exe of the window that covers the screen
HWND MainTray();                         // Windows' own Shell_TrayWnd (never ours)
bool IsWin11();   // shellx.cpp
namespace Explorer { void Hide(); void KeepHidden(); void Restore(bool rebuild = true); }   // rebuild: restart Explorer when its taskbar can't draw (see shellx.cpp)
namespace Dock { bool Register(HWND h, const RECT& mon, int hpx); void Reserve(HWND h, const RECT& mon, int hpx); void Remove(HWND h); }
void Launch(const ws& target, const ws& args = L"", bool admin = false, const ws& dir = L"");   // async ShellExecute
struct ScreenMode { ws device, name; bool internal = false; int hz = 0; std::vector<int> rates; };   // displaymode.cpp: DeskMode's core inside DeskBar
struct DockSnap { std::vector<std::pair<ws, int>> rates; int mode = -1, saver = -1; };   // the screens and power as they were before docking
std::string DockSnapText(const DockSnap& s); bool DockSnapParse(const std::string& text, DockSnap& s);
std::vector<ScreenMode> ScreenModes(); bool SetScreenRates(const std::vector<std::pair<ws, int>>& want, bool (*blocked)() = nullptr); int PowerModeNow(); void SetPowerModeNow(int mode);
void OpenDeskModePanel(Wnd* from); void DeskModeGo(bool max); void DeskModePower(int mode, int want, const wchar_t* who, bool battery = false); void DeskModeFirst(); void ToggleBorderless(HWND h); bool CanToggleBorderless(HWND h); int PickRate(const ScreenMode& s, int want); void DeskModeTick(); void DeskModeHotkeysStart(); bool DeskModeAppRunning();
// Go easy when the charger is unplugged (displaymode.cpp); the power notifications and the 80% / 20% reminders (battery.cpp)
void DeskModeOnPower(bool ac); int EasyWant(int was, bool ac, bool on); DockSnap EasyUndo(const DockSnap& before, const DockSnap& set, const DockSnap& now); void EasyKeep(DockSnap& before, const DockSnap& set, DockSnap& dock);
std::string EasyText(const DockSnap& before, const DockSnap& set); bool EasyParse(const std::string& text, DockSnap& before, DockSnap& set);
// DeskMode's screen layout, HDR and "Stay awake at your desk" (deskscreens.cpp)
void ConnectedScreens(int& count, bool& external);   // plugged in, drawn on or not
int LayoutNow(); void LayoutSwitch(int id, std::function<void()> done); void LayoutRecover(); bool LayoutGoBack(); int RunLayoutGuard(); bool LayoutRemember(int prev, uint64_t due = 0); int LayoutPending(); void LayoutKeep();
extern std::function<bool(int)> g_layoutApply;
struct HdrScreen { ws device; LUID adapter; UINT32 target; bool on = false, newApi = false; };
std::vector<HdrScreen> HdrScreens(); void HdrSet(const HdrScreen& h, bool on);
struct LidIo { std::function<bool(GUID&)> scheme; std::function<bool(const GUID&, DWORD&)> get; std::function<bool(const GUID&, DWORD)> set; };
void AwakeLid(bool want, const LidIo& io, const ws& file, bool keep = false); void StayAwakeUpdate(); void StayAwakeStop(); void StayAwakeEnd();
void PowerWatchStart(); int BatteryNudge(int pct, bool ac, int& said); void BatteryRemindChanged(); bool BatteryToastSelfTest(ws& detail);
ws DeskDrawerExe();   // DeskDrawer's exe when it is the user's folder handler ("Open folders with DeskDrawer" is on), else empty
bool ExplorerAsDeskDrawer(const ws& target, const ws& args, ws& arg);   // would this launch of File Explorer open DeskDrawer instead? arg = what to give it
void OpenProps(const ws& path);
void ToggleDesktop();                                                                               // Show desktop / bring the windows back, like Win+D
void SendKeys(std::initializer_list<WORD> vks);                                                    // press in order, release in reverse
void ForceForeground(HWND h);            // SetForegroundWindow with the F24 trick; never AttachThreadInput
ws ClassOf(HWND h);
ws ExePathOfPid(DWORD pid);

// ---------- top-level windows (scanned on a helper thread) ----------
struct WinInfo { HWND h = nullptr; DWORD pid = 0; ws title, exe, aumid, family; bool minimized = false, flashing = false; };
struct WinSnap { std::vector<WinInfo> list; HWND fg = nullptr; };       // list is top of z-order first
void WinTrackerStart();
std::shared_ptr<const WinSnap> WinSnapshot();
void WinTrackerOnChange(std::function<void()> f);                       // called on the UI thread
void WinTrackerPoke();                                                  // scan soon
void SetFlashing(HWND h, bool on);
bool IsFlashing(HWND h);
ws PackageFamilyFromPath(const ws& exe);
ws AumidOfShortcut(const ws& lnk);
bool WinMoveSelfTest(ws& detail);                                      // winmove.cpp: the maximized-edge and hidden-window rules
bool GuardThreadSelfTest(ws& detail);
bool MenuGuardSelfTest(ws& detail);                                    // winmove.cpp: a right-click menu runs what you pick, and no touch strip sits over it
std::vector<MenuItem> BarMenuItems();                           // bar.cpp: the bar's right-click menu                                  // winmove.cpp: the touch guard strips on their own thread
bool TrayClickSelfTest(ws& detail);                                    // tray.cpp: a re-added icon's cell still clicks
bool WinMoveMoreSelfTest(ws& detail);                                  // winmove.cpp: touch on the bar edge, dropping and sending windows between screens
void GesturesStart();                                                   // three-finger swipe down on the touchpad minimises everything (gesture.cpp)
struct SwipeTracker { bool armed = false; float sx = 0, sy = 0, lx = 0, ly = 0; int Feed(int fingers, float x, float y); };   // 1 = a three-finger swipe down just ended, 2 = one up

// ---------- system state (each service runs on its own thread; the UI only reads snapshots) ----------
struct BattState { bool present = false, charging = false, ac = false, saver = false; int pct = 100; int secsLeft = -1; };
BattState Battery();
// A charger too small for what the PC is doing flips Windows' charging flag every few seconds (seen 2026-12-24). Green at once after plugging in;
// once it has stopped while still plugged in, green again only after 30 s without another stop.
struct ChargeHold { bool seen = false, lost = false; uint64_t since = 0; bool Step(bool ac, bool flag, uint64_t now); };
BattState BattFrom(const SYSTEM_POWER_STATUS& s);      // sys.cpp: what Windows' answer means (saver is read separately)
struct Glyph; struct BattGlyph;
void BattShow(BattGlyph* fill, Glyph* outline, const BattState& b);   // the battery icon: on battery / charging (green, bolt) / plugged in, not charging (a plug)
struct NetState {
    enum Kind { None, WiFi, Ether, Other } kind = None; int bars = 0; bool internet = false, airplane = false, wifiOn = false, btOn = false, btPresent = false, wifiPresent = false, needsSignIn = false;
    ws name, adapter, status = L"Not connected", ip, btSubtitle;
};
NetState NetSnap();
struct WifiNet { ws ssid, band, security; int bars = 0, pct = 0; bool secured = false, connected = false, enterprise = false, saved = false; };   // saved: this PC has its password already
bool WifiBefore(const WifiNet& a, const WifiNet& b);   // list order: connected, saved, then by signal
void WifiForget(const ws& ssid, std::function<void()> cb);
int WifiDump();   // --wifilist
// wlan.cpp: Windows' own Wi-Fi engine, and the sign-in page check
void WlanOnChange(std::function<void()> f);            // joined, dropped or a profile changed (called on Windows' thread)
bool WlanSaved(std::set<ws>& names);
bool WlanCurrentSsid(ws& ssid);                        // false = can't tell; true with "" = not connected
bool WlanForget(const ws& ssid);
ws WlanReasonKind(DWORD reason);                       // "" ok, "password", or a message
ws WlanConnectSaved(const ws& ssid, int timeoutMs);    // "" joined, "password", "none" = not a saved network, or a message
int PortalProbe();                                     // 0 online, 1 a sign-in page is in the way, -1 no answer
int PortalVerdict(int httpStatus, const std::string& bodyStart);
struct BtDev { ws name, id; bool connected = false; int battery = -1; std::vector<ws> ids; };   // ids: every Windows entry of this one device (classic + LE halves), so Forget touches only it   // battery: percent, -1 = Windows does not know
ws BtAddressFromId(const ws& id);                          // "AABBCCDDEEFF", "" when the id has none
std::vector<std::pair<ws, int>> BtBatteries();             // (device instance id in capitals, percent) for every Bluetooth device that reports its charge
void BtForget(const BtDev& dev, std::function<void(bool ok)> cb);
void NetStart();
void NetRefresh();
void NetSetWifi(bool on); void NetSetBt(bool on); void NetSetAirplane(bool on);
void NetHotspot(bool query, bool on, std::function<void(int state)> cb);          // state: -1 unknown, 0 off, 1 on
void WifiScan(bool fresh, std::function<void(bool access, std::vector<WifiNet>)> cb);
std::vector<WifiNet> WifiLast();
int WifiTest(const ws& ssid, bool keep);   // --wifitest <ssid> [--keep]: a drop and reconnect (or just the connect call), logged
void WifiConnect(const ws& ssid, const ws& pass, const ws& user, bool usePass, std::function<void(ws err)> cb);   // err: "" ok, "password", or a message
void WifiDisconnect();
void BtDevices(std::function<void(std::vector<BtDev>)> cb);
std::vector<BtDev> BtCached();
void BtFindNew(std::function<void(std::vector<BtDev>, bool done)> cb); void BtPair(const ws& id, std::function<void(int)> cb);   // unpaired devices nearby (~10 s); pair one: 0 ok, 1 cancelled, 2 failed
void BtConnectAudio(const ws& deviceId, bool connect, std::function<void(int)> cb);   // result 0 done, 1 not an audio device, 2 failed
void MediaStart();
void MediaOpenSource();
void MediaCmd(int cmd);                                                           // 0 play/pause, 1 next, 2 previous

// ---------- display / power toggles ----------
struct DispInfo { ws friendly; bool internal = false; };
DispInfo DisplayInfoFor(const ws& gdiDevice);
void BrightOpen(const Mon& m, std::function<void(bool avail, int value)> cb);     // opens the channel on a worker (DDC can take seconds)
void BrightSet(const ws& device, int pct);
int BrightRead(const ws& device);                                                 // latest known value, -1 if none
int NightLightIsOn();                                                             // -1 unknown
bool NightLightSet(bool on);
int RotationLocked();                                                             // -1 not available, 0 free, 1 locked
void RotationSetLocked(bool locked);
int EnergySaverIsOn();                                                            // -1 unknown
int EnergySaverLast();                                                            // the last answer, never waits
bool EnergySaverSet(bool on);
void ToggleTouchKeyboard();
struct VolState { bool ok = false, muted = false; float vol = 0; ws device; };
VolState Volume();
int AudioDeviceGen();   // goes up whenever an output or microphone comes, goes or becomes the main one (the Sound page reloads itself on it)
struct MicState { bool ok = false, muted = false; ws id; };   // the main microphone; muted = no app using the main or the call microphone hears anything
MicState Mic();
struct MediaState { bool active = false, playing = false; ws title, artist, source; ImgP art; };
MediaState Media();
// audio: every COM call happens on one MTA thread; results come back on the UI thread
struct AudioDev { ws id, name; bool def = false; float vol = -1; };
struct AppAudio { ws name, exe; DWORD pid = 0; float vol = 0; bool muted = false; ws routed; };
void AudioSetVolume(float v, bool unmute = true);
void AudioToggleMute();
void AudioDevices(std::function<void(std::vector<AudioDev>)> cb);
void AudioMics(std::function<void(std::vector<AudioDev>)> cb);
void AudioSetMicMute(bool mute);
void AudioSetDefault(const ws& id, std::function<void()> done);
void AudioSetDeviceVolume(const ws& id, float v);
void AudioApps(std::function<void(std::vector<AppAudio>)> cb);
void AudioSetAppVolume(const ws& exe, DWORD pid, float v);
void AudioSetAppMute(const ws& exe, DWORD pid, bool mute);
void AudioRouteApp(const ws& exe, DWORD pid, const ws& deviceId);   // empty = follow the default again
ws AudioShortName(const ws& n);
// sounddesk.cpp: "Sound follows your desk". side: 0 away, 1 at the desk, -1 not seen yet; last[side] = the output used there last.
struct SoundDesk {
    int side = -1; ws last[2];
    int steady = 0, tries = 0; bool hand = false; ws want, cand, skip; uint64_t until = 0, candAt = 0, looked = 0;   // not saved
    // Every 2 s. docked: DeskMode's monitor + charger. hold: a full-screen game. pick[side]: the id chosen in Settings, "" = the one used there last.
    // Returns the output to switch to now, or "".
    ws Step(bool docked, bool hold, const ws& def, const std::vector<ws>& present, const ws pick[2], uint64_t now);
    std::string Text() const; void Parse(const std::string& text);
};
void SoundDeskTick(bool docked, bool hold); void SoundDeskReset(); void SoundDeskUserPicked();   // UI thread
ws SoundPickName(const ws& pick);   // what a Settings pick ("id<tab>name") reads as
void AudioStart();
void AudioOnDefaultChanged(std::function<void()> f);                 // called on the audio thread
void MirrorStart();                                                   // restore "also play" devices
void MirrorRemove(const ws& deviceId);
void AudioPost(std::function<void()> job);                           // run on the audio thread
void SysNotify();
void SysStart();                                 // starts battery / audio / network / media threads
void SysOnChange(std::function<void()> f);       // UI thread, coalesced
void SysPoke();                                  // something changed on the UI side (e.g. user toggled airplane): refresh now
ws KeyboardLabel(HWND fg);                       // "ENG", "ΕΛ", ... ("" if only one layout is installed)

// ---------- clock panel timer and stopwatch (timers.cpp) ----------
struct Timers {   // wall-clock milliseconds, 0 = not running / not set
    int64_t end = 0, len = 0, left = 0, swStart = 0, swSum = 0, dndOff = 0;   // dndOff: when Do not disturb goes off again
    void Start(int64_t ms, int64_t now); void Pause(int64_t now); void Resume(int64_t now); void Reset(); int64_t Left(int64_t now) const;
    void SwToggle(int64_t now); void SwReset(); int64_t SwElapsed(int64_t now) const;
    std::string Text() const; static Timers Parse(const std::string& s);
};
Timers& TimersState(); void TimersStart(); void TimersChanged(); bool TimersSelfTest(ws& detail);
int64_t UnixMs(); int64_t ParseDuration(const ws& typed); ws DurationText(int64_t ms); ws TimeOfDay(int64_t unixMs);
void ToastShow(const ws& xml, const ws& title, const ws& body, const wchar_t* tag, bool quiet); void ToastRemove(const wchar_t* tag);   // battery.cpp; blocking, any thread with WinRT

// ---------- quick settings: Project, VPN, Focus (quickmore.cpp) ----------
bool VpnIsOn(); void VpnRefresh(std::function<void()> done);      // as last read; read again on a worker, done on the UI thread
int DndCached(); void DndRefresh(std::function<void()> done);     // -2 not asked, -1 can't be read, 0 off, 1 on
void DndTimeUp(); void DndWatch(); bool QuickMoreSelfTest(ws& detail);

// ---------- panels (flyouts) ----------
enum class Panel { None, Start, Quick, Clock, Clip, Notif };
// notifpanel.cpp: notifications centre (Win+N, bell on the bar) over Windows' UserNotificationListener
bool NotifKeyIsOurs(UINT vk, bool winDown, bool ctrl, bool alt, bool shift, bool on); void NotifStart(); int NotifCount(); bool NotifSelfTest(ws& detail);
void NotifDotsSync();   // the dot on app buttons: call after the buttons or the list change
// taskprogress.cpp: download/copy progress on app buttons (ITaskbarList3)
void TaskProgressAttach(HWND tray); void TaskProgressApply(); bool TaskProgressFor(const std::vector<WinInfo>& wins, int& state, float& frac); bool TaskProgressSelfTest(ws& detail);
// clipboard.cpp: clipboard history (Win+V), pinned snippets saved encrypted, private copies never kept
constexpr size_t kClipMaxRecent = 25, kClipMaxPinned = 50, kClipMaxChars = 20000;   // ~1 MB at most for a full history of the longest texts
struct ClipItem { ws text; bool pinned = false; uint64_t at = 0; };          // at: unix seconds it was copied (0 = unknown)
struct ClipStore {
    std::vector<ClipItem> pinned, recent;                                     // newest first
    bool Add(const ws& t, uint64_t at);                                       // false = not kept (blank or too long)
    bool Pin(const ws& t, bool on); void Remove(const ws& t); void ClearRecent();
    std::vector<const ClipItem*> Find(const ws& q) const;                     // pinned first, then recent; case-insensitive
    size_t Bytes() const;
};
struct ClipFlags { bool exclude = false, viewerIgnore = false; int canInclude = -1; };   // what the copying app said about privacy (-1: nothing)
ws ClipSkipReason(const ClipFlags& f, const ws& ownerExe, const ws& text);   // "" = keep it
bool ClipIsPasswordApp(const ws& exe);
bool ClipKeyIsOurs(UINT vk, bool winDown, bool ctrl, bool alt, bool shift, bool on);   // hooks.cpp: Win+V opens DeskBar's clipboard
bool ClipSavePins(const std::vector<ClipItem>& pins, const ws& path); bool ClipLoadPins(std::vector<ClipItem>& pins, const ws& path);
ws ClipPreview(const ws& t, size_t maxChars);
void ClipStart(); void ClipClearHistory(); void ClipSetOn(bool on); ClipStore& ClipHistory(); bool ClipSelfTest(ws& detail); void OpenClipboardPanel(Wnd* from);
// webwidget.cpp: extras you switch on in DeskBar settings, drawn on the bar
struct WidgetDef { const wchar_t* id; const wchar_t* name; };
extern const WidgetDef kWidgets[]; extern const int kWidgetCount;
bool HasWidget(const ws& id); void SetWidget(const ws& id, bool on); void WidgetsApply(); ws WebSearchUrl(const ws& typed);
void TogglePanel(Panel p, Wnd* from, const char* page = nullptr);
void ClosePanels();
Panel OpenPanel();
void PrewarmPanels();
void OpenSettingsWindow();

// ---------- hover previews ----------
struct PreviewReq { Wnd* wnd; View* anchor; ws key, name, iconKey; std::vector<WinInfo> wins; bool touch; };
void PreviewOpen(const PreviewReq& r, const wchar_t* why = L"?");
void PreviewHideSoon();
void PreviewCancelHide();
void PreviewClose(const wchar_t* why = L"?");
unsigned PreviewCloseGen();
bool PreviewShowingFor(const ws& key);
void PreviewSnapshot(const ws& path);   // debug

// ---------- taskbar pins by app id (Start menu uses these) ----------
bool TaskbarHasApp(const ws& aumid);
void TaskbarPinApp(const ws& aumid);
void TaskbarUnpinApp(const ws& aumid);
// ---------- Win key type-ahead (shared memory filled by the input helper process) ----------
ws TypeAheadTake(bool& enter, bool& esc);
void TypeAheadEnd();

// ---------- snap layouts (snaplayouts.cpp) ----------
struct Zf { float x, y, w, h; };   // a zone as fractions of the work area
struct SnapWin { bool visible = false, minimised = false, own = false, elevated = false, hung = false; DWORD style = 0, ex = 0; ws cls; };
std::vector<std::vector<Zf>> SnapSets(float wDip, float hDip); RECT SnapZoneRect(const RECT& work, const Zf& z); int SnapNext(const std::vector<RECT>& zones, int from, UINT vk);
ws SnapSkipReason(const SnapWin& w);   // "" = may be snapped
bool SnapKeyIsOurs(UINT vk, bool winDown, bool ctrl, bool alt, bool shift, bool on);
bool SnapBarSet(bool off, const wchar_t* key); void SnapLayoutsApply(); void SnapLayoutsRemove();   // SnapBarSet: true = it had something to do
void SnapDragStart(HWND h); bool SnapDrop(HWND h); void SnapPickerKey();   // SnapDrop: true = dropped on a zone and moved
void SnapSelfTest(const std::function<void(const wchar_t*, bool, const ws&)>& check);

// ---------- app lifecycle ----------
constexpr DWORD kExitQuit = 0x0DB30000;             // quit on purpose. Not 0: Windows' "End task" on a not-responding bar ends it with 0, and it must come back
bool SupervisorLeaves(DWORD code, bool killed, bool shuttingDown);   // supervisor.cpp
constexpr DWORD kExitRestart = 0x0DB30003;          // AppQuit(true): a restart we asked for (not 3, which abort() also uses)
bool CrashLoop(std::vector<uint64_t>& crashes, uint64_t now, DWORD code, bool killed);   // supervisor.cpp
void AppQuit(bool restart);                       // false: quit and give Windows its taskbar back
bool ReplaceProgramSelfTest(ws& detail); int RunInstall(); int RunUninstall(); int EdgeSwipeSet(bool off); void EdgeSwipeOnUpdate(); bool EdgeSwipeSelfTest(ws& detail);   // Windows' edge swipes off once with admin, back on uninstall (install.cpp)
bool UpdateFetchLatest(ws& path); bool EvictOlderCopies(); void EnsureSignInTask(); void SetSignInTask(bool on); ws SignInTaskState(); int SignInTest(const ws& report);   // the scheduled task that starts DeskBar at sign-in (install.cpp)
// update.cpp: once-a-day look for a newer release on GitHub, and "update now" (details at the top of that file)
ws Sha256HexOf(const std::string& d); ws UpdateHashFor(const std::string& sums, const ws& file);
ws UpdateBuiltFor(const std::string& sums, const ws& file); ws UpdateStamp(int64_t unixSeconds);
bool UpdateReleaseNotNewer(const ws& releaseBuilt, const ws& mine);   // update.cpp: true = never offer that release (it is not later than this build; a list without build times is older than any build that has one)   // "# built <file> <yyyyMMddTHHmmssZ>" lines in the release list (update.cpp)
ws UpdateSelfBuilt(); ws UpdateDay(const ws& stamp); ws DeskAppBuilt(const ws& name);   // build times, for Settings > Desk apps
void UpdateStart(); void UpdateCheck(); void UpdateNow(); bool UpdateNewer(); bool UpdateBusy(); ws UpdateStatus(); void UpdateListen(std::function<void()> f); int UpdateTest(const ws& report);
void BarsWorkAreaUpkeep();

// ---------- input helper process ----------
void HooksEnsure(DWORD parentPid);
void HooksListen(); void StartKeyPressed();
void WinMoveStart();
void WinMoveTick(int n);
ws WallpaperThemeId(); ws DeskSettingsExport(); ws DeskSettingsImport(); void TrimMemoryIfIdle();   // extras.cpp

// ---------- window helpers ----------
void SendToNextScreen(HWND h);

// ---------- icons ----------
// key forms: "exe:<path>", "aum:<AUMID>", "file:<path>" (any shell path).  Returns null until the image has arrived; onReady runs on the UI thread.
ImgP IconGet(const ws& key, int px); size_t IconTrim(size_t keep, uint64_t idleMs = 600000); bool IconTrimSelfTest(ws& detail); bool IconStuckSelfTest(ws& detail); bool IconRetrySelfTest(ws& detail); bool SaverStuckSelfTest(ws& detail);
void IconInit(); ws IconCachedFile(const ws& key, int px);   // icons.cpp: the cached picture for the stand-in bar (empty = none)
bool IconSettled(const ws& key, int px);   // arrived or failed for good (starts the fetch if neither)
ws ShellNameOf(const ws& key);          // display name for "aum:..." / "exe:..." keys (blocking: call from workers)

// ---------- pinned taskbar apps ----------
struct PinInfo {
    ws entry, name, exe, aumid, family, launch, iconKey;
    bool ok = false;
};
PinInfo ResolvePin(const ws& entry);     // uses pins.cache
RECT PopupSpot(const RECT& popup, const RECT& owner, const RECT& work);   // winmove.cpp: where a popup goes so it opens on its owner's screen
ws FollowAppUpdate(const ws& exePath);   // a Squirrel app's exe after an update: the same file in the newest app-* folder (Discord)
std::vector<ws> WindowsTaskbarPins();     // first run: the pins Windows' own taskbar had, in its order (blocking: call from a worker)
void SavePinCache(const std::vector<PinInfo>& pins);
std::vector<PinInfo> LoadPinCache();
bool PinMatchesWindow(const PinInfo& p, const WinInfo& w);
ws WinGroupKey(const WinInfo& w);        // key for unpinned grouping
ws WinGroupName(const WinInfo& w);
ws WinIconKey(const WinInfo& w);

// deskapps.cpp: Desk 4.0, the suite in one place (one theme file for all three apps, Settings > Desk apps installs and updates the others)
bool SharedThemeFilesMoved();   // cheap, any thread
void SharedThemeTick();   // SharedThemeRead/Write: core.h
int FolderHandlerCheck();   // folders back to File Explorer while DeskDrawer's exe is missing (every 2 s)
bool UpdateGet(const ws& url, std::string& out, size_t cap); ws UpdateHashFor(const std::string& sums, const ws& file); ws Sha256HexOf(const std::string& d);
void DeskAppsCheck(); void DeskAppInstall(const ws& name); ws DeskAppExe(const ws& name); ws DeskAppState(const ws& name);
void StartupWatchStart();   // startupwatch.cpp: DeskTune's new-startup warning
int DeskAppCount(); ws DeskAppName(int i); ws DeskAppWhat(int i); wchar_t DeskAppGlyph(int i);
void DeskAppsChanged();   // settingswin.cpp: redraw the Desk apps page
bool ThemesSeparate(); ws ThemeOf(const ws& app); void ThemeSet(const ws& app, const ws& id); void ThemesSetSeparate(bool on);   // deskapps.cpp: Settings > Colours
Json DeskDrawerSettings(); bool DeskDrawerIsDefault(); void DeskDrawerSet(const ws& key, const ws& value);
void SettingsReopenAfterRestart(); void SettingsReopenCheck(); void SettingsOpenFromApp(int code);   // settingswin.cpp
struct DeskSettingEntry { ws title, words, sub, target; };   // Start's search lists Desk's own Settings: its pages ("desk:page:N") and every setting ("desk:find:N")
const std::vector<DeskSettingEntry>& DeskSettingEntries();
void SettingsOpenTarget(const ws& target);   // opens the window straight on that page (and flashes the setting): no other page shows first
void QuickOpenPage(const ws& page, HMONITOR mon);   // quickpanel.cpp: Quick Settings opens already on wifi|bt|sound|display (no main page first)
int SettingsPageForCode(int code); int PageNamed(const ws& n);   // settingswin.cpp: which page another app's code, or a --page name, opens
ws ExeOfOpenCommand(const ws& cmd); ws DeskDrawerPipeName();   // shellx.cpp / deskapps.cpp, for the launch self-test
// appbuttons.cpp: recent files on an app's button, and Win+1..9
struct AppDoc { ws name, path, exe, args; bool folder = false; ws hint; };   // a file (path), or Windows' own command for it (exe + args)
bool RecentTracking();
ws ImplicitAppId(const ws& exe);
ws RecentLinkName(const ws& args);
ws RecentPlace(ws where, bool online);
ws RecentArgs(const ws& path);
std::vector<AppDoc> AppRecentRead(const ws& aumid, const ws& exe);       // blocking
void AppRecentWatch(const ws& aumid, const ws& exe, bool now);           // keep this app's list ready; now: read it again
std::vector<AppDoc> AppRecentFor(const ws& aumid, const ws& exe);        // the ready copy, never blocks
void AppRecentOpen(const AppDoc& d, const ws& aumid, const ws& exe);
enum class PinDo { Launch, Focus, Minimise, Next };
int NumKeyPin(UINT vk, bool winDown, bool ctrl, bool alt, bool on);      // 1-9, or 0: not ours
PinDo PinKeyAction(int wins, bool inFront, bool shift);
void PinHotkey(int n, bool shift);                                       // bar.cpp: the n-th pinned app
bool AppButtonsSelfTest(ws& detail);
bool LaunchSelfTest(ws& detail);   // launchtest.cpp
