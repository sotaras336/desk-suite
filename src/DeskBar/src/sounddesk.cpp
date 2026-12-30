#include "pch.h"
#include "app.h"
#include <sstream>

// "Sound follows your desk" (Settings > DeskMode, off by default): on plugging in, sound moves to the desk's speakers or headset; on unplugging, back.
// The desk is DeskMode's own (a monitor and the charger). Each side's output is the one picked in Settings, or the one used there last.

ws SoundDesk::Step(bool docked, bool hold, const ws& def, const std::vector<ws>& present, const ws pick[2], uint64_t now) {
    if (now - looked > 10000) cand.clear();   // the PC slept or nothing was looking: that time was not "in use"
    looked = now;
    if (side < 0) side = docked;   // first look after switching it on: only note where we are
    if (docked != (side == 1)) {
        cand.clear();   // nothing is remembered while the two disagree: Windows moves the sound by itself as cables come and go
        if (++steady < 5 || hold) return {};   // ~10 s, so a monitor that drops out for a moment changes nothing
        side = docked; steady = 0; skip.clear(); tries = 0;
        want = hand ? ws() : pick[side].empty() ? last[side] : pick[side];   // one chosen by hand since plugging stays
        until = now + 60000;   // desk audio can appear many seconds after the screen
    }
    steady = 0; hand = false;
    if (!want.empty()) {
        // three goes and no more: something that keeps taking the output back ("Also play" with Bluetooth) is not fought for a minute
        if (def != want && now < until && tries < 3) { if (std::find(present.begin(), present.end(), want) == present.end()) return {}; ++tries; return want; }
        if (def != want) skip = def;   // it never showed up: what Windows fell back to is not a choice, so it doesn't replace what is remembered
        want.clear(); cand.clear();
    }
    if (def != cand) { cand = def; candAt = now; }
    else if (!def.empty() && def != skip && now - candAt >= 30000) { last[side] = def; skip.clear(); }   // in use for a while = "used there"
    return {};
}
std::string SoundDesk::Text() const { return std::to_string(side) + "\n" + Narrow(last[0]) + "\n" + Narrow(last[1]) + "\n"; }
void SoundDesk::Parse(const std::string& text) {
    std::istringstream in(text); std::string a, b, c; std::getline(in, a); std::getline(in, b); std::getline(in, c);
    side = a == "0" ? 0 : a == "1" ? 1 : -1; last[0] = Widen(b); last[1] = Widen(c);
}

namespace {
SoundDesk g_sd; bool g_loaded = false;
SoundDesk& State() { if (!g_loaded) { g_loaded = true; std::string t; if (ReadAll(DataPath(L"sound-desk.txt"), t)) g_sd.Parse(t); } return g_sd; }
ws IdOfPick(const ws& pick) { return pick.substr(0, pick.find(L'\t')); }
}
ws SoundPickName(const ws& pick) {
    size_t tab = pick.find(L'\t'); return pick.empty() || tab == ws::npos ? ws(L"The one I used there last") : AudioShortName(pick.substr(tab + 1));
}
void SoundDeskReset() { SoundDesk& s = State(); s.side = -1; s.steady = 0; s.want.clear(); s.cand.clear(); s.skip.clear(); }   // just switched on: where we are now is not a change
void SoundDeskUserPicked() { SoundDesk& s = State(); s.want.clear(); s.skip.clear(); s.hand = true; }   // an output chosen by hand wins, also over a switch still to come

void SoundDeskTick(bool docked, bool hold) {
    AudioDevices([docked, hold](std::vector<AudioDev> d) {
        if (!S.soundFollow) return;
        SoundDesk& s = State(); ws def; std::vector<ws> ids;
        for (auto& a : d) { ids.push_back(a.id); if (a.def) def = a.id; }
        std::string before = s.Text(); int was = s.side; ws pick[2] = {IdOfPick(S.soundAway), IdOfPick(S.soundDesk)};
        ws to = s.Step(docked, hold, def, ids, pick, Now());
        if (was >= 0 && s.side != was) Log(L"sound follows desk: now %s, wanted output %s", s.side ? L"at the desk" : L"away", s.want.empty() ? L"none remembered" : s.want.c_str());
        if (!to.empty()) { Log(L"sound follows desk: moving the sound to %s", to.c_str()); AudioSetDefault(to, nullptr); }
        if (s.Text() != before) WriteAtomic(DataPath(L"sound-desk.txt"), s.Text());
    });
}
