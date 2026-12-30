#pragma once
#include "app.h"

// DeskMode's two automatic extras (gameevening.cpp): a preset per game, and evening brightness + night light. Both off until switched on in Settings.
struct GamePreset { ws exe; int lapHz = 0, monHz = 0, mode = 2, saver = 0, bright = -1; };   // exe: file name, small letters. -1 = leave it; Hz 0 = the highest
ws GamePresetText(const GamePreset& p); bool GamePresetParse(const ws& text, GamePreset& p);

// What the two features read and change; the self-test hands in pretend screens, processes and values.
struct AutoIo {
    ws dir;                                                      // where the state files live
    std::function<std::map<DWORD, ws>()> processes;              // pid -> exe file name, small letters
    std::function<bool()> fullGame;
    std::function<std::vector<ScreenMode>()> screens;
    std::function<bool()> onAc;
    std::function<int(bool ac)> mode; std::function<void(bool ac, int mode)> setMode;
    std::function<int()> saver; std::function<void(bool)> setSaver;
    std::function<void(const std::vector<std::pair<ws, int>>&)> setRates;
    std::function<std::map<ws, int>()> bright; std::function<void(const ws&, int)> setBright;   // by screen: "internal" or the monitor's name
    std::function<ws(const ScreenMode&)> brightKey;
    std::function<int()> night; std::function<void(bool)> setNight;
};
// One look at the games: apply a preset for one that started, put things back once all have closed. started = the processes that were already running when watching began.
void GameStep(const AutoIo& io, const std::vector<GamePreset>& presets, std::set<DWORD>& old);
bool EveningOn(int minuteOfDay, int from, int to); long long EveningEdge(long long nowMinutes, int from, int to);
bool PresetHoldsPower(const ws& dir);   // a game preset has changed rates, power mode or Energy saver and not put them back yet
// Evening or morning change, once. False = a screen did not answer yet: call again.
bool EveningStep(const AutoIo& io, bool enabled, long long nowMinutes, int from, int to, int level);

// displaymode.cpp / display.cpp
bool GameFullscreenUp(ws* who = nullptr);
int PowerModeFor(bool ac); void SetPowerModeFor(bool ac, int mode);
bool BrightNow(const ws& device, int& value, bool fresh = false);   // opens the screen's channel if needed and reads it; waits (DDC: seconds). fresh: false unless it answered just now

void AutoPresetsTick();                                          // UI thread, every 2 s
std::vector<std::pair<ws, ws>> GameChoices();                    // (exe, what to call it): games seen full screen, then programs running now
