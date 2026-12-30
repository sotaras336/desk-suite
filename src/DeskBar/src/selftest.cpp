#include "pch.h"
#include "app.h"
#include "search.h"
#include "flyout.h"
#include "gameevening.h"
#include "netpages.h"
#include "bar.h"

bool StartSearchSelfTest(ws& detail);   // startpanel.cpp
bool ClockSelfTest(ws& detail);         // clockpanel.cpp
// "DeskBar.exe --selftest <file>": checks the services that need no UI and writes PASS/FAIL lines to <file>.
int RunSelfTest(const ws& outFile) {
    std::string out; int fails = 0;
    auto check = [&](const wchar_t* name, bool ok, const ws& detail = L"") { out += Narrow(Fmt(L"%s %s %s\r\n", ok ? L"PASS" : L"FAIL", name, detail.c_str())); if (!ok) fails++; };
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED); UiGfxInit();
    DeleteFileW(DataPath(L"searchhabits.txt").c_str());   // the test's own data folder (DB3_DATA), before any search reads it: picks from earlier runs piled up to the cap and "search learns" failed
    { Json j = Json::O(); j.Set(L"a", Json::S(L"h\u00E9llo \"q\"\n")); Json arr = Json::A(); arr.a.push_back(Json::N(1.5)); arr.a.push_back(Json::B(true)); j.Set(L"b", arr);
      Json r = Json::Parse(j.Dump(2)); check(L"json roundtrip", r.Find(L"a") && r.Find(L"a")->s == L"h\u00E9llo \"q\"\n" && r.Find(L"b") && r.Find(L"b")->a.size() == 2 && r.Find(L"b")->a[0].n == 1.5); }
    check(L"score prefix", Score(L"Calculator", L"calc") > 90); check(L"score none", Score(L"Notepad", L"calc") == 0); check(L"score acronym", Score(L"Visual Studio Code", L"vsc") > 70);
    check(L"score greek accents", Score(L"\u039C\u03AC\u03C1\u03BA\u03BF\u03C2", L"\u03BC\u03B1\u03C1\u03BA") > 90); check(L"score typo", Score(L"Firefox", L"fierfox") > 0);
    auto first = [](const ws& q) { auto r = SearchLocal(q); return r.empty() ? ws() : r[0].title; };
    check(L"calc", first(L"2+2*3") == L"= 8", first(L"2+2*3")); check(L"calc percent", first(L"50%") == L"= 0.5", first(L"50%"));
    check(L"units length", first(L"5 ft in cm") == L"= 152.4 cm", first(L"5 ft in cm")); check(L"units temp", first(L"30 c to f") == L"= 86 \u00B0F", first(L"30 c to f")); check(L"units data", first(L"2 gb in mb") == L"= 2048 MB", first(L"2 gb in mb"));
    {   // Start search
        check(L"calc: numbers as Windows writes them", PlainNumbers(L"1,000*2", L'.', L',') == L"1000*2" && PlainNumbers(L"1,234,567.5+2,5", L'.', L',') == L"1234567.5+2.5"
            && PlainNumbers(L"1.000,5*2.5", L',', L'.') == L"1000.5*2.5" && PlainNumbers(L"1,000+0,125", L',', L'.') == L"1.000+0.125");
        auto offers = [](const wchar_t* q, const wchar_t* uri) { bool win = false, desk = false; for (auto& r : SearchLocal(q)) if (r.kind == RKind::Setting) { win |= r.target == uri; desk |= r.target == L"desk:page:3"; } return win && desk; };
        check(L"search: dark mode, themes, personalization offer Windows' page and Desk's", offers(L"dark mode", L"ms-settings:colors") && offers(L"themes", L"ms-settings:themes") && offers(L"personalization", L"ms-settings:personalization"));
        auto file = [](const wchar_t* p) { return Result{RKind::File, FileNameOf(p), L"", p, 1, L""}; };
        auto kept = StillMatching(L"repo", {file(L"C:\\x\\report.docx"), file(L"C:\\x\\rep.txt"), file(L"C:\\repo\\notes.txt")});
        auto two = StillMatching(L"proj report", {file(L"C:\\proj\\report.docx"), file(L"C:\\other\\report.docx")});
        check(L"search: only file rows that still match are kept while typing", kept.size() == 1 && kept[0].title == L"report.docx" && two.size() == 1 && two[0].target == L"C:\\proj\\report.docx");
        uint64_t t = Now(); auto net = SearchLocal(L"\\\\db3-no-such-host\\share\\a"); uint64_t ms = Now() - t;
        check(L"search: a network path is not looked at on the screen thread", ms < 500 && !net.empty() && net[0].kind == RKind::Run, Fmt(L"%d ms", (int)ms));
        { ws d; bool ok = StartSearchSelfTest(d); check(L"search: Enter opens what Best match says", ok, d); }
    }
    { if (!UiHwnd()) UiInit(); ws d; bool ok = NetPagesSelfTest(d); check(L"settings: Wi-Fi and Bluetooth pages against pretend networks and devices", ok, d); }
    { ws d; bool ok = SettingsLeaveSelfTest(d); check(L"settings: a click outside closes it, its own pickers and panels don't", ok, d); }   // pumps messages: keep it ahead of the tests that make temporary panels (their callbacks are still queued when they are gone)
    check(L"expand ~", ExpandPath(L"~") == KnownFolder(FOLDERID_Profile)); check(L"expand drive", ExpandPath(L"C:Users") == L"C:\\Users");
    check(L"run box shell:", !SearchLocal(L"shell:startup").empty() && SearchLocal(L"shell:startup")[0].kind == RKind::Run);
    check(L"resolve cmd", !ResolveCommand(L"notepad").empty());
    {   // Desk's own Settings in Start's search: Desk's page first, Desk's quick page for Wi-Fi, Windows' entry kept (and labelled) where Desk has none
        auto find = [](const ws& q, const ws& title) { for (auto& r : SearchLocal(q)) if (r.kind == RKind::Setting && r.title == title) return r; return Result{RKind::File, L"", L"", L"", 0, L""}; };
        auto c = SearchLocal(L"colours"); check(L"search: colours -> Desk Colours page first", !c.empty() && c[0].kind == RKind::Setting && c[0].target == L"desk:page:3", c.empty() ? L"(none)" : c[0].target);
        auto w = find(L"wifi", L"Wi-Fi"); check(L"search: wifi -> Desk Wi-Fi page", w.target == L"desk:quick:wifi" && w.subtitle == L"Desk quick settings", w.target);
        int winWifi = 0; for (auto& r : SearchLocal(L"wifi")) if (r.kind == RKind::Setting && r.title == L"Wi-Fi") winWifi++; check(L"search: no second (Windows) Wi-Fi entry", winWifi == 1);
        auto u = find(L"windows update", L"Windows Update"); check(L"search: windows update stays Windows'", u.target == L"ms-settings:windowsupdate" && u.subtitle == L"Windows settings", u.target);
        auto t = find(L"taskbar", L"Taskbar"); check(L"search: taskbar -> Desk Taskbar page", t.target == L"desk:page:0", t.target);
        auto f = find(L"clipboard history", L"Clipboard history"); check(L"search: a single Desk setting", f.target.rfind(L"desk:find:", 0) == 0 && f.subtitle == L"Desk settings \u00B7 Taskbar", f.subtitle);
        auto pr = find(L"download and copy progress", L"Download and copy progress"), nd = find(L"unread", L"Dot on apps with new notifications");
        check(L"search: the progress and dot switches are found", pr.target.rfind(L"desk:find:", 0) == 0 && nd.target.rfind(L"desk:find:", 0) == 0, pr.target + L" " + nd.target);
        bool ok = true; for (auto& e : DeskSettingEntries()) ok = ok && e.target.rfind(L"desk:", 0) == 0 && _wtoi(e.target.c_str() + 10) >= 0 && e.target.find(L':', 5) == 9; check(L"search: Desk targets parse", ok && DeskSettingEntries().size() > 40);
    }
    {   // custom colour: softness and a fade toward a chosen colour (the 2026-11-24 request); the old 4-field id still reads the same
        ws keep = ThemeIdNow(); SetTheme(L"custom:200:100:80:90:50:30"); const ThemeDef& t = CurrentTheme();
        bool parsed = fabsf(t.softness - 0.5f) < 0.01f && fabsf(t.fadeHue - 30) < 0.01f && fabsf(t.sat - 0.8f) < 0.01f;
        auto end = FadeEnd(t, Col(K::Bar), 100, 0); float mx = std::max({end.r, end.g, end.b}); bool warm = mx == end.r && end.r > end.b;   // hue 30 = orange: red leads
        SetTheme(L"custom:200:40"); bool old = CurrentTheme().softness == 0 && CurrentTheme().fadeHue < 0 && ThemeGrad() == 40;
        SetTheme(keep); check(L"colour: softness + fade colour", parsed && warm && old);
    }
    {   // a partial path typed from somewhere inside a usual folder: <profile>\dxtest-search\inner\a.txt found as "dxtest-search\inner\a.txt"
        ws base = KnownFolder(FOLDERID_Profile) + L"\\dxtest-search"; SHCreateDirectoryExW(nullptr, (base + L"\\inner").c_str(), nullptr);
        { std::string z; WriteAtomic(base + L"\\inner\\a.txt", z); }
        auto r = SearchLocal(L"dxtest-search\\inner\\a.txt"); bool found = !r.empty() && r[0].kind == RKind::File && EqI(r[0].target, base + L"\\inner\\a.txt");
        check(L"partial relative path", found, r.empty() ? L"(no result)" : r[0].target);
        { ws d; bool ok = FileIndexSelfTest(d); check(L"file index rebuilds full paths", ok, d); }
        { ws d; bool ok = FileIndexScanSelfTest(d); check(L"file index saves a scan (the crash)", ok, d); }
        { ws d; bool ok = FileIndexIdleSelfTest(d); check(L"file index is let go when nobody searches", ok, d); }
        { ws d; bool ok = IconTrimSelfTest(d); check(L"icons: unused icons are let go, held ones stay", ok, d); }
        { ws d; bool ok = IconStuckSelfTest(d); check(L"icons: a stuck one doesn't hold up the rest", ok, d); }
        { ws d; bool ok = IconRetrySelfTest(d); check(L"icons: a failed one is tried again", ok, d); }
        { ws d; bool ok = SaverStuckSelfTest(d); check(L"energy saver: a stuck call costs the wait once", ok, d); }
        { ws d; bool ok = TrayClickSelfTest(d); check(L"tray: an icon removed and added again still takes clicks", ok, d); }
    { ws d; bool ok = ReplaceProgramSelfTest(d); check(L"update: a new file that can't go in leaves the old one whole", ok, d); }
    { ws d; bool ok = EdgeSwipeSelfTest(d); check(L"edge swipes: off then on puts back what was there", ok, d); }
        {   // search that learns: what you pick for a query rises for that query (and longer ones that start the same), and nothing else moves
            HabitRecord(L"dxtest qq", RKind::File, L"C:\\dxtest\\picked.txt"); HabitRecord(L"dxtest qq", RKind::File, L"C:\\dxtest\\picked.txt");
            double same = HabitBoost(L"dxtest qq", RKind::File, L"C:\\dxtest\\picked.txt"), longer = HabitBoost(L"dxtest qqx", RKind::File, L"C:\\dxtest\\picked.txt");
            double other = HabitBoost(L"dxtest qq", RKind::File, L"C:\\dxtest\\other.txt"), unrelated = HabitBoost(L"zzz", RKind::File, L"C:\\dxtest\\picked.txt");
            check(L"search learns: a result picked twice rises for that search", same >= 45 && longer > 0 && longer < same && other == 0 && unrelated == 0, Fmt(L"same %.0f longer %.0f other %.0f unrelated %.0f", same, longer, other, unrelated));
        }
        { ws d; bool ok = WinMoveSelfTest(d); check(L"windows: maximized-size and hidden-under-bar rules", ok, d); }
        { ws d; bool ok = GuardThreadSelfTest(d); check(L"touch guard: strips on their own thread, made afresh on demand", ok, d); }
        { ws d; bool ok = LaunchSelfTest(d); check(L"launch paths: DeskDrawer, DeskTune and the settings window are found and reached", ok, d); }   // launchtest.cpp
        {   // folders always open: a folder handler whose DeskDrawer.exe is gone goes back to Explorer, and comes back with the exe. HKCU is a scratch key here, never the real one
            HKEY fake; RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\DB3SelfTest\\hkcu", 0, nullptr, 0, KEY_ALL_ACCESS, nullptr, &fake, nullptr);
            HKEY probe; bool isolated = RegOverridePredefKey(HKEY_CURRENT_USER, fake) == ERROR_SUCCESS && RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft", 0, KEY_READ, &probe) != ERROR_SUCCESS;
            if (!isolated) { RegOverridePredefKey(HKEY_CURRENT_USER, nullptr); RegCloseKey(fake); check(L"folders: scratch registry", false, L"could not isolate HKCU, test skipped so the real folder handler is untouched"); }
            else {
            wchar_t t[MAX_PATH]; GetTempPathW(MAX_PATH, t); ws exe = ws(t) + L"db3-selftest\\gone\\DeskDrawer.exe"; DeleteFileW(exe.c_str()); DeleteFileW(DataPath(L"folders-given-back.txt").c_str());
            auto put = [](const wchar_t* key, const ws& v) { RegSetKeyValueW(HKEY_CURRENT_USER, key, nullptr, REG_SZ, v.c_str(), DWORD((v.size() + 1) * 2)); };
            for (auto* cls : {L"Directory", L"Drive"}) { ws s = ws(L"Software\\Classes\\") + cls + L"\\shell"; put(s.c_str(), L"deskdrawer"); put((s + L"\\deskdrawer\\command").c_str(), L"\"" + exe + L"\" \"%1\""); }
            put(L"Software\\Classes\\CLSID\\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\\shell\\opennewwindow\\command", L"\"" + exe + L"\" shell:Home");
            const wchar_t* bin = L"Software\\Classes\\CLSID\\{645FF040-5081-101B-9F08-00AA002F954E}\\shell\\open\\command";
            const wchar_t* theirs = L"Software\\Classes\\CLSID\\{20D04FE0-3AEA-1069-A2D8-08002B30309D}\\shell\\open\\command";
            const wchar_t* chosen = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\AutoplayHandlers\\UserChosenExecuteHandlers\\StorageOnArrival";
            const wchar_t* explore = L"Software\\Classes\\Directory\\shell\\explore\\command";
            const wchar_t* theirVerb = L"Software\\Classes\\Drive\\shell\\open\\command";
            put(explore, L"\"" + exe + L"\" \"%1\""); put(theirVerb, L"other.exe");
            put(bin, L"\"" + exe + L"\" \"bin:\""); put(theirs, L"other.exe"); put(chosen, L"DeskDrawerOpenFolder");
            SHCreateDirectoryExW(nullptr, DataPath(L"drawer-data").c_str(), nullptr); WriteAtomic(DataPath(L"drawer-data\\explorer-takeover.txt"), "done");
            DeleteFileW(DataPath(L"drawer-data\\explorer-catch-off.txt").c_str());
            bool firstWaits = FolderHandlerCheck() == 0 && DeskDrawerIsDefault(), gaveBack = FolderHandlerCheck() == 1 && !DeskDrawerIsDefault();
            HKEY k; bool winE = RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Classes\\CLSID\\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\\shell\\opennewwindow", 0, KEY_READ, &k) != ERROR_SUCCESS;
            bool drive = RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Classes\\Drive\\shell\\deskdrawer", 0, KEY_READ, &k) != ERROR_SUCCESS;
            bool waitsForExe = FolderHandlerCheck() == 0;
            wchar_t now[64] = L""; DWORD nn = sizeof now; RegGetValueW(HKEY_CURRENT_USER, chosen, nullptr, RRF_RT_REG_SZ, nullptr, now, &nn);
            bool icons = RegOpenKeyExW(HKEY_CURRENT_USER, bin, 0, KEY_READ, &k) != ERROR_SUCCESS && RegOpenKeyExW(HKEY_CURRENT_USER, theirs, 0, KEY_READ, &k) == ERROR_SUCCESS && ws(now) == L"MSOpenFolder"
                && RegOpenKeyExW(HKEY_CURRENT_USER, explore, 0, KEY_READ, &k) != ERROR_SUCCESS && RegOpenKeyExW(HKEY_CURRENT_USER, theirVerb, 0, KEY_READ, &k) == ERROR_SUCCESS;
            SHCreateDirectoryExW(nullptr, (ws(t) + L"db3-selftest\\gone").c_str(), nullptr); { std::string z; WriteAtomic(exe, z); }
            check(L"folders: a DeskDrawer removed just after a takeover leaves that off next time", FileExists(DataPath(L"drawer-data\\explorer-catch-off.txt")));
            bool comesBack = FolderHandlerCheck() == 2 && !FileExists(DataPath(L"folders-given-back.txt"));
            RegOverridePredefKey(HKEY_CURRENT_USER, nullptr); RegCloseKey(fake); RegDeleteTreeW(HKEY_CURRENT_USER, L"Software\\DB3SelfTest"); DeleteFileW(exe.c_str());
            check(L"folders: a missing DeskDrawer gives folders back to Explorer, and takes them again when it is back", firstWaits && gaveBack && winE && drive && icons && waitsForExe && comesBack,
                  Fmt(L"wait %d back %d winE %d drive %d icons %d waits %d returns %d", firstWaits, gaveBack, winE, drive, icons, waitsForExe, comesBack));
            }
        }
        { ws d; bool ok = MenuGuardSelfTest(d); check(L"right-click menu: what you pick runs, no touch strip over the menu", ok, d); }
        { ws d; bool ok = FreshSelfTest(d); check(L"search: a file made just now is found before the next scan", ok, d); }
        if (GetEnvironmentVariableW(L"DB3_UNINSTALL_LOOKUP", nullptr, 0)) {   // read-only: which installed-programs entry each app in Start maps to (nothing is run)
            CatalogLoad(); int shown = 0; std::string rep; check(L"lookup: apps in the catalog", !CatalogApps().empty(), Fmt(L"%d", (int)CatalogApps().size()));
            for (auto& a : CatalogApps()) {
                ws exe = AppTargetPath(a.id), cmd, listed; bool store = a.id.find(L'!') != ws::npos, f = !store && FindUninstall(a.name, exe, cmd, listed);
                rep += Narrow(Fmt(L"lookup %s: %s\n", a.name.c_str(), store ? L"Store app, its Settings page" : f ? (L"\"" + listed + L"\" -> " + cmd).c_str() : (L"not found (exe " + exe + L")").c_str()));
                if (++shown >= 400) break;
            } ws lp = DataPath(L"lookup.txt"); check(L"lookup: report written", WriteAtomic(lp, rep), Fmt(L"%d apps, %d bytes to %s", shown, (int)rep.size(), lp.c_str()));
        }
        {   // uninstall command lines as Windows keeps them
            ws e1, a1, e2, a2, e3, a3; bool s1 = SplitCommand(L"\"C:\\Program Files\\App\\unins000.exe\" /SILENT", e1, a1), s2 = SplitCommand(L"MsiExec.exe /X{1234-ABCD}", e2, a2), s3 = SplitCommand(L"C:\\Users\\x\\AppData\\Local\\Discord\\Update.exe --uninstall", e3, a3);
            check(L"uninstall: commands split into program and arguments", s1 && s2 && s3 && e1 == L"C:\\Program Files\\App\\unins000.exe" && a1 == L"/SILENT" && e2 == L"MsiExec.exe" && a2 == L"/X{1234-ABCD}" && e3 == L"C:\\Users\\x\\AppData\\Local\\Discord\\Update.exe" && a3 == L"--uninstall", e3 + L" | " + a3);
        }
        DeleteFileW((base + L"\\inner\\a.txt").c_str()); RemoveDirectoryW((base + L"\\inner").c_str()); RemoveDirectoryW(base.c_str());
    }
    check(L"package family", PackageFamilyFromPath(L"C:\\Program Files\\WindowsApps\\Claude_2.3.1.0_x64__pzs8sxrjxfjjc\\app\\claude.exe") == L"Claude_pzs8sxrjxfjjc");
    { PinInfo p; p.exe = L"C:\\x\\a.exe"; WinInfo w; w.exe = L"c:\\X\\A.EXE"; check(L"pin match exe", PinMatchesWindow(p, w)); PinInfo q; q.aumid = L"Foo!App"; WinInfo w2; w2.aumid = L"foo!app"; check(L"pin match aumid", PinMatchesWindow(q, w2)); }
    check(L"short name", AudioShortName(L"Headphones (2- Sam's Buds Pro)") == L"Sam's Buds Pro", AudioShortName(L"Headphones (2- Sam's Buds Pro)"));
    check(L"short name: a microphone is called by its device", AudioShortName(L"Microphone (JBL Quantum 360)") == L"JBL Quantum 360" && AudioShortName(L"Surface Stereo Microphones (Surface Audio)") == L"Surface Stereo Microphones");
    {   // a file cut short at every possible length, or junk, never throws or reads past its end, and says it was not well-formed
        Json j = Json::O(); j.Set(L"a", Json::S(L"x\u00E9\U0001F600\"y")); Json arr = Json::A(); arr.a.push_back(Json::N(-1.5e3)); arr.a.push_back(Json::O()); j.Set(L"b", arr); j.Set(L"c", Json::B(false));
        std::string full = j.Dump(2) + "\n", esc = "{\"k\": \"\\uD83D\\uDE00 \\u00e9\"}"; int okCut = 0, threw = 0;
        for (const std::string* src : {&full, &esc}) for (size_t n = 0; n < src->size(); n++) { bool ok = true; try { Json::Parse(src->substr(0, n), &ok); } catch (...) { threw++; } if (ok && n + 1 < src->size()) okCut++; }
        bool fullOk = false, escOk = false; Json::Parse(full, &fullOk); Json e2 = Json::Parse(esc, &escOk);
        bool junk = true; for (std::string bad : {std::string(), std::string(4, '\0'), std::string("{\"a\":"), std::string("[[[[[[[[[["), std::string("{\"a\" 1}"), std::string("{} x"), std::string("\xEF\xBB\xBF{\"u\":\"\\uD8")}) { bool ok = true; Json::Parse(bad, &ok); junk = junk && !ok; }
        std::string deep(100000, '['); bool deepOk = true; Json::Parse(deep, &deepOk);
        check(L"settings file cut short or junk: read safely and reported as broken", threw == 0 && okCut == 0 && fullOk && escOk && junk && !deepOk && e2.Find(L"k") && e2.Find(L"k")->s.size() == 4, Fmt(L"threw %d, cut-short read as fine %d, full %d", threw, okCut, (int)fullOk));
    }
    {   // a broken settings.json: set aside, the copy from the save before is used (pins kept), and the broken file is not lost
        Settings keep = S; ws path = DataPath(L"settings.json"), bak = DataPath(L"settings.bak.json"), broken = DataPath(L"settings.broken.json"); DeleteFileW(broken.c_str());
        S.taskbarPins = {L"first"}; SaveSettingsNow(); S.taskbarPins = {L"good", L"pins"}; SaveSettingsNow();   // two saves: the spare copy holds the first
        S.taskbarPins = {L"second"}; SaveSettingsNow(); std::string cut = "{\"TaskbarPins\": [\"gar"; WriteAtomic(path, cut);   // the spare now holds "good", "pins"; the file is cut short
        S = Settings(); LoadSettings(); bool fromBak = S.taskbarPins.size() == 2 && S.taskbarPins[0] == L"good" && SettingsRecovered(); std::string kept; ReadAll(broken, kept);
        std::string now; bool rewritten = ReadAll(path, now) && [&] { bool ok = false; Json::Parse(now, &ok); return ok; }();
        WriteAtomic(path, std::string(64, '\0')); DeleteFileW(bak.c_str()); S = Settings(); LoadSettings(); bool noBak = S.taskbarPins.empty();   // zeros and no spare: the defaults, no crash
        check(L"broken settings: the copy from the save before is used, the broken file is kept aside", fromBak && kept == cut && rewritten && noBak, Fmt(L"pins %d, kept %d bytes", (int)S.taskbarPins.size(), (int)kept.size()));
        DeleteFileW(broken.c_str()); S = keep; SaveSettingsNow();
    }
    {   // the friendly crash report finds the newest crash it hasn't offered yet (DeskBar's crash.txt, written by the crash filter and the watchdog)
        ws f = DataPath(L"crash.txt"); std::string keepTxt; bool had = ReadAll(f, keepTxt);
        WriteAtomic(f, "2099-01-01 10:00:00  DeskBar crashed: code c0000005, x\r\n  DeskBar!Foo+0x1\r\n\r\n2099-01-02 03:04:05  DeskBar stopped answering for 21 s and was restarted\r\n\r\nnot a header line\r\n");
        CrashSeen a = CrashNewest(L"", L"2000-01-01 00:00:00"), b = CrashNewest(L"2099-01-02 03:04:05", L"2000-01-01 00:00:00"), c = CrashNewest(L"", L"2100-01-01 00:00:00");
        check(L"crash report: newest crash found once, old ones skipped", a.app == L"DeskBar" && a.when == L"2099-01-02 03:04:05" && b.app.empty() && c.app.empty(), a.app + L" " + a.when);
        if (had) WriteAtomic(f, keepTxt); else DeleteFileW(f.c_str());
    }
    { Settings keep = S; S.taskbarPins = {L"a", L"b"}; S.edgeResistance = 3; S.launchCounts[L"x"] = 4; SaveSettingsNow(); S = Settings(); LoadSettings(); check(L"settings roundtrip", S.taskbarPins.size() == 2 && S.edgeResistance == 3 && S.launchCounts[L"x"] == 4); S = keep; SaveSettingsNow(); }   // write the real settings back: run against the real data folder, the test pins "a", "b" stayed in the file and replaced the user's pins at the next start
    check(L"measure text", MeasureText(L"Hello", FText(12)).w > 10);
    { ws d; bool ok = ClipSelfTest(d); check(L"clipboard history: list, pins, privacy, Win+V, panel", ok, d); }   // clipboard.cpp
    { ws d; bool ok = AppButtonsSelfTest(d); check(L"app buttons: recent files, Win+1..9", ok, d); }   // appbuttons.cpp
    { ws d; bool ok = NotifSelfTest(d); check(L"notifications centre: list, Win+N, panel", ok, d); }   // notifpanel.cpp
    { ws d; bool ok = TaskProgressSelfTest(d); check(L"taskbar progress: state rules and the window apps report to", ok, d); }   // taskprogress.cpp
    { ws d; bool ok = AccSelfTest(d); check(L"accessibility: Tab reaches every button, each has a name, high contrast colours", ok, d); }   // ui_access.cpp
    {   // panels on short screens: a 1080p screen leaves ~806 dip at 125% and ~664 at 150% (Start's footer with the power button used to be cut off)
        std::unique_ptr<Flyout> st(MakeStartPanel());
        for (float h : {806.f, 664.f}) { float got = st->ContentHeight(h); check(h > 700 ? L"start fits 125% 1080p" : L"start fits 150% 1080p", got <= h + 0.5f, Fmt(L"%.0f of %.0f dip", got, h)); }
        std::unique_ptr<Flyout> qp(MakeQuickPanel()), cp(MakeClockPanel());
        for (Flyout* f : {qp.get(), cp.get()}) { float got = f->root->Measure({f->widthDip, 1e5f}).h; check(f == qp.get() ? L"quick settings fits 150% 1080p" : L"calendar fits 150% 1080p", got <= 664.5f, Fmt(L"%.0f dip", got)); }
    }
    {   // this PC's own taskbar pins: every one must resolve to a shortcut on disk or an installed app
        auto pins = WindowsTaskbarPins(); bool ok = true; ws bad, order;
        for (auto& p : pins) { if (StartsI(p, L"app:") ? ShellNameOf(L"aum:" + p.substr(4)).empty() : !FileExists(p)) { ok = false; bad = p; } order += (order.empty() ? L"" : L", ") + (StartsI(p, L"app:") ? ShellNameOf(L"aum:" + p.substr(4)) : StemOf(p)); }
        check(L"windows taskbar pins", ok, Fmt(L"%d in order: %s %s", (int)pins.size(), order.c_str(), bad.c_str()));
    }
    {   // a touchpad swipe (many small deltas) is one step, and the inertia tail right after it adds none
        int early = 0; for (int i = 0; i < 5; i++) early += WheelStep(0.1f);
        int one = WheelStep(0.6f), tail = 0; for (int i = 0; i < 20; i++) tail += WheelStep(0.4f);
        check(L"wheel: small deltas make one step", early == 0 && one == 1 && tail == 0, Fmt(L"%d %d %d", early, one, tail));
    }
    {   // touchpad: three fingers sliding down then lifting is a swipe; a short slide, a sideways one or four fingers is not
        auto run = [](std::initializer_list<std::tuple<int, float, float>> frames) { SwipeTracker t; int got = 0; for (auto& [n, x, y] : frames) got += t.Feed(n, x, y); return got; };
        int down = run({{1, .5f, .3f}, {3, .5f, .3f}, {3, .5f, .45f}, {3, .51f, .6f}, {2, .5f, .62f}, {0, 0, 0}});
        int shortSlide = run({{3, .5f, .3f}, {3, .5f, .38f}, {0, 0, 0}}), side = run({{3, .2f, .3f}, {3, .6f, .5f}, {0, 0, 0}}), up = run({{3, .5f, .7f}, {3, .5f, .3f}, {0, 0, 0}});
        int four = run({{3, .5f, .3f}, {4, .5f, .4f}, {4, .5f, .7f}, {3, .5f, .7f}, {0, 0, 0}});
        check(L"touchpad: three-finger swipe down", down == 1 && !shortSlide && !side && !up && !four, Fmt(L"%d %d %d %d %d", down, shortSlide, side, up, four));
    }
    {   // Wi-Fi: the list order, what a failed join means, and the sign-in page check's verdict
        WifiNet on, known, strong, weak; on.connected = true; on.pct = 10; known.saved = true; known.pct = 20; strong.pct = 90; weak.pct = 30;
        std::vector<WifiNet> v{weak, strong, known, on}; std::sort(v.begin(), v.end(), WifiBefore);
        bool order = v[0].connected && v[1].saved && v[2].pct == 90 && v[3].pct == 30;
        bool why = WlanReasonKind(0).empty() && WlanReasonKind(0x00048005 /*a security failure*/) == L"password" && WlanReasonKind(0x00010011) != L"password";
        bool portal = PortalVerdict(200, "Microsoft Connect Test") == 0 && PortalVerdict(302, "") == 1 && PortalVerdict(200, "<html>Welcome to Hotel") == 1 && PortalVerdict(511, "") == 1;
        check(L"wifi: list order, failure kinds, sign-in check", order && why && portal, Fmt(L"%d %d %d", (int)order, (int)why, (int)portal));
    }
    check(L"bluetooth: address from a device id", BtAddressFromId(L"Bluetooth#Bluetooth00:11:22:33:44:55-aa:bb:cc:0d:ee:ff") == L"AABBCC0DEEFF" && BtAddressFromId(L"short").empty() && BtAddressFromId(L"BluetoothLE#xx-zz:bb:cc:dd:ee:ff").empty(), L"");
    {   // Discord-style update: the pinned app-1.0.9266 folder is gone, app-1.0.10000 has the exe: the pin follows it (and 10000 beats 9266 by number, not by letters)
        wchar_t t[MAX_PATH]; GetTempPathW(MAX_PATH, t); ws root = ws(t) + L"db3-selftest-sq"; CreateDirectoryW(root.c_str(), nullptr);
        for (const wchar_t* v : {L"app-1.0.9267", L"app-1.0.10000"}) { CreateDirectoryW((root + L"\\" + v).c_str(), nullptr); HANDLE h = CreateFileW((root + L"\\" + v + L"\\Z.exe").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr); if (h != INVALID_HANDLE_VALUE) CloseHandle(h); }
        ws old = root + L"\\app-1.0.9266\\Z.exe", now = root + L"\\app-1.0.10000\\Z.exe";
        check(L"pins: an updated Squirrel app is followed to its new folder", FollowAppUpdate(old) == now && FollowAppUpdate(now) == now && FollowAppUpdate(root + L"\\other\\Z.exe") == root + L"\\other\\Z.exe", FollowAppUpdate(old));
        DeleteFileW((root + L"\\app-1.0.9267\\Z.exe").c_str()); DeleteFileW(now.c_str()); RemoveDirectoryW((root + L"\\app-1.0.9267").c_str()); RemoveDirectoryW((root + L"\\app-1.0.10000").c_str()); RemoveDirectoryW(root.c_str());
    }
    {   // a popup that opened on the other screen lands centred on its owner, inside the owner's screen
        RECT a = PopupSpot({-2000, 100, -1400, 500}, {200, 100, 1400, 900}, {0, 0, 1920, 1040}), b = PopupSpot({-2000, 100, -1400, 500}, {1500, 700, 1900, 1000}, {0, 0, 1920, 1040});
        check(L"popups: centred on the owner, kept on its screen", a.left == 500 && a.top == 300 && a.right == 1100 && a.bottom == 700 && b.right <= 1920 && b.bottom <= 1040 && b.left >= 0 && b.right - b.left == 600, Fmt(L"%d,%d,%d,%d | %d,%d,%d,%d", (int)a.left, (int)a.top, (int)a.right, (int)a.bottom, (int)b.left, (int)b.top, (int)b.right, (int)b.bottom));
    }
    {   // the search widget: addresses open as they are, everything else is a Google search with the text percent-encoded as UTF-8
        check(L"search widget: words become a Google search", WebSearchUrl(L"  hello world ") == L"https://www.google.com/search?q=hello%20world");
        check(L"search widget: a web address opens as it is", WebSearchUrl(L"example.com/a?b=1") == L"https://example.com/a?b=1" && WebSearchUrl(L"https://x.org") == L"https://x.org" && WebSearchUrl(L"3.14") == L"https://www.google.com/search?q=3.14");
        check(L"search widget: Greek is encoded, empty opens nothing", WebSearchUrl(L"\x03B5\x03C1").find(L"q=%CE%B5%CF%81") != ws::npos && WebSearchUrl(L"   ").empty());
    }
    {   // the bar's "main screen" is the primary monitor, whichever side of the others it is on (the work-area upkeep depends on it)
        int prim = 0; bool same = true; for (auto& m : Monitors()) if (m.primary) { prim++; same = m.h == MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY); }
        check(L"exactly one primary monitor, found the same way the bar upkeep finds it", prim == 1 && same, Fmt(L"%d primary", prim));
    }
    {   // the update check: the checksum of "abc" and the line the release list uses
        std::string sums = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad *DeskBar-Setup.exe\r\n" + std::string(64, 'c') + " *DeskTune-Setup.exe\n";
        check(L"update: sha-256 of abc", Sha256HexOf("abc") == L"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        check(L"update: reads the checksum for a file", UpdateHashFor(sums, L"DeskBar-Setup.exe") == Sha256HexOf("abc") && UpdateHashFor(sums, L"deskTune-setup.exe") == Widen(std::string(64, 'c')) && UpdateHashFor(sums, L"DeskMode-Setup.exe").empty());
        std::string dated = sums + "# built DeskBar-Setup.exe 20261125T101500Z\r\n# built DeskTune-Setup.exe 2026-11-25\n";
        check(L"update: reads when a release file was built, ignores a bad date, and the dates don't break the checksums",
            UpdateBuiltFor(dated, L"deskbar-setup.exe") == L"20261125T101500Z" && UpdateBuiltFor(dated, L"DeskTune-Setup.exe").empty() && UpdateBuiltFor(sums, L"DeskBar-Setup.exe").empty() && UpdateHashFor(dated, L"DeskBar-Setup.exe") == Sha256HexOf("abc"),
            UpdateBuiltFor(dated, L"DeskBar-Setup.exe"));
        check(L"update: a build that knows its time is never offered an older or undated release (only a later one)",
            UpdateReleaseNotNewer(L"", L"20261124T221200Z") && UpdateReleaseNotNewer(L"20261120T100000Z", L"20261124T221200Z") && UpdateReleaseNotNewer(L"20261124T221200Z", L"20261124T221200Z")
            && !UpdateReleaseNotNewer(L"20261126T080000Z", L"20261124T221200Z") && !UpdateReleaseNotNewer(L"", L"") && !UpdateReleaseNotNewer(L"20261120T100000Z", L""));
        check(L"update: link time stamps are written as UTC dates", UpdateStamp(1764065700) == L"20251125T101500Z" && UpdateStamp(0).empty(), UpdateStamp(1764065700));
    check(L"update: build times read as a day", UpdateDay(L"20261125T101500Z") == L"25 Nov 2026" && UpdateDay(L"").empty() && UpdateDay(L"20261325T101500Z").empty(), UpdateDay(L"20261125T101500Z"));
    }
    {   // File Explorer requests that DeskDrawer takes over (when it is the folder handler), and the ones that stay with Explorer
        ws a;
        check(L"explorer: no arguments -> DeskDrawer's Home", ExplorerAsDeskDrawer(L"explorer.exe", L"", a) && a == L"shell:Home");
        check(L"explorer: /select, -> the file path itself", ExplorerAsDeskDrawer(L"C:\\Windows\\explorer.exe", L"/select,\"C:\\a b\\c.txt\"", a) && a == L"C:\\a b\\c.txt");
        check(L"explorer: the File Explorer app id counts too", ExplorerAsDeskDrawer(L"shell:AppsFolder\\Microsoft.Windows.Explorer", L"", a) && a == L"shell:Home");
        check(L"explorer: a folder path or another shell: place stays with Explorer", !ExplorerAsDeskDrawer(L"explorer.exe", L"C:\\Users", a) && !ExplorerAsDeskDrawer(L"explorer.exe", L"shell:RecycleBinFolder", a));
        check(L"explorer: other programs are never touched", !ExplorerAsDeskDrawer(L"notepad.exe", L"", a) && !ExplorerAsDeskDrawer(L"C:\\x\\myexplorer.exe", L"", a));
        ws dd = DeskDrawerExe(); check(L"explorer: DeskDrawer's exe is empty or a real file", dd.empty() || FileExists(dd), dd);
    }
    { ws d; bool ok = WinMoveMoreSelfTest(d); check(L"windows: touch on the bar's edge, drops and moves between screens", ok, d); }
    {   // colours: what each theme id means and the colours it gives. DeskDrawer's and DeskTune's self-tests check the very same table, so the three apps look like one.
        const uint32_t ins[6] = {0x1167C4, 0x0A4096, 0x4CC2FF, 0xFFFFFF, 0x000000, 0x2BB673};   // the accent, a background, a light accent, white, black, a green (greens never move)
        struct Row { const wchar_t* id; uint32_t want[6]; };   // 0xAARRGGBB
        const Row rows[] = {
            {L"pink", {0xFFC67299, 0xFFC46890, 0xFFFA6AC2, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}}, {L"blue", {0xFF1167C4, 0xFF0A4096, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}},
            {L"teal", {0xFF11C4AE, 0xFF0A9688, 0xFF4CFFE1, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}}, {L"red:30", {0xFFC4112D, 0xFF960A1D, 0xFFFF4C70, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}},
            {L"black", {0xFF353535, 0xFF282828, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}}, {L"white", {0xFFDFDFDF, 0xFFE7E7E7, 0xFF009DEE, 0xFF1B1B1B, 0xFFFFFFFF, 0xFF2BB673}},
            {L"glass", {0x3D202020, 0x3D181818, 0xFF4CC2FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}}, {L"custom:200", {0xFF1193C4, 0xFF0A6C96, 0xFF4CD6FF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}},
            {L"custom:120:40:50:60", {0xFF285B25, 0xFF1C451B, 0xFF82D279, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}},
            {L"dark", {0xFF02010C, 0xFF020109, 0xFF584CFF, 0xFFFFFFFF, 0xFF000000, 0xFF2BB673}}, {L"light", {0xFFDDEDFF, 0xFFE5F1FF, 0xFF009DEE, 0xFF1B1B1B, 0xFFFFFFFF, 0xFF2BB673}},
        };
        ws bad;
        for (auto& r : rows) { float g; ThemeDef t = ThemeFromId(r.id, g);
            for (int i = 0; i < 6; i++) { auto c = ColFor(t, ins[i]); int got[4] = {(int)lroundf(c.a * 255), (int)lroundf(c.r * 255), (int)lroundf(c.g * 255), (int)lroundf(c.b * 255)}; bool same = true;
                for (int k = 0; k < 4; k++) same = same && abs(got[k] - (int)((r.want[i] >> (24 - 8 * k)) & 255)) <= 2;   // float here, double in the C# apps: a step or two apart at most
                if (!same) bad += Fmt(L"%s %06X gave %02X%02X%02X%02X, want %08X; ", r.id, ins[i], got[0], got[1], got[2], got[3], r.want[i]); } }
        check(L"colours: every theme gives the suite's colours (the table all three apps check)", bad.empty(), bad);
        float g1, g2, g3, g4; ThemeDef a = ThemeFromId(L"blue:40", g1), b = ThemeFromId(L"custom:-30", g2), c = ThemeFromId(L"custom:200:150:120:-5", g3), d = ThemeFromId(L"PURPLE", g4);
        check(L"colours: theme ids are read the same way as in DeskDrawer and DeskTune", EqI(a.id, L"blue") && g1 == 40 && b.hue == 330 && g2 == -1 && c.hue == 200 && g3 == 100 && c.sat == 1 && c.val == 0 && EqI(d.id, L"purple") && g4 == -1,
              Fmt(L"blue:40 -> %s %.0f; custom:-30 -> hue %.0f; clamped -> fade %.0f sat %.2f val %.2f", a.id, g1, b.hue, g3, c.sat, c.val));
#ifdef PINK
        const wchar_t* fallback = L"pink";
#else
        const wchar_t* fallback = L"blue";
#endif
        { float g; ThemeDef x = ThemeFromId(L"nonsense", g), y = ThemeFromId(L"x:40", g); check(L"colours: a broken theme name falls back to this build's colour (DeskDrawer and DeskTune do the same)", EqI(x.id, fallback) && EqI(y.id, fallback), ws(x.id) + L" " + y.id); }
        check(L"colour picker: the colour and the fade are rounded (DeskDrawer and DeskTune round the same way)", ColourIdOf(0.25f, L"", true, 199.6f, 39.5f, 100) == L"custom:200:40" && ColourIdOf(0.25f, L"", true, 200.4f, 0.4f, 100) == L"custom:200:0", ColourIdOf(0.25f, L"", true, 199.6f, 39.5f, 100));
        bool ends = ColourIdOf(0.05f, L"", true, 200, 30, 100) == L"white" && ColourIdOf(0.95f, L"blue", false, 200, 30, 100) == L"black";
        bool named = ColourIdOf(0.25f, L"blue", false, 205, 40, 100) == L"blue:40" && ColourIdOf(0.25f, L"blue", true, 200, 0, 100) == L"custom:200:0" && ColourIdOf(0.25f, L"", true, 200, 40, 80) == L"custom:200:40:80:100";
        check(L"colour picker: the ids it makes (black and white ends, a ready-made colour with a fade, a custom one)", ends && named, ColourIdOf(0.25f, L"", true, 200, 40, 80));
        ws back;   // open the picker on a colour and press OK without touching it: the same colour comes back
        { float gn, gs; ThemeDef n = ThemeFromId(L"", gn), s = ThemeFromId(L"custom:250:54:100:6:0:223", gs); bool same = gn == 54 && gs == 54 && n.fadeHue == s.fadeHue;
          for (uint32_t c : ins) { auto a = ColFor(n, c), b = ColFor(s, c); same = same && a.r == b.r && a.g == b.g && a.b == b.b; }
#ifndef PINK
          check(L"colours: nothing chosen = the Dark colour, with its fade", same && EqI(n.id, L"dark"), n.id);
#endif
          check(L"colour picker: Light left untouched stays Light, White stays White", ColourIdOf(0.04f, L"light", false, 212, 0, 100) == L"light" && ColourIdOf(0.04f, L"", false, 212, 0, 100) == L"white" && ColourIdOf(0.04f, L"light", true, 212, 0, 100) == L"white"); }
        for (const wchar_t* id : {L"custom:120:40:50:60", L"custom:200:0", L"custom:10:25:100:30", L"black", L"white"}) { float g; ThemeDef t = ThemeFromId(id, g); ws got = ColourIdOf(LightStart(t), L"", false, t.hue, g > 0 ? g : 0, t.sat * 100); if (got != id) back += ws(id) + L" -> " + got + L"; "; }
        check(L"colour picker: reopened on a colour, it gives the same colour back", back.empty(), back);
    }
    {   // the start-up read, in the test's own folder: a fresh one wears the default, a saved colour stays
        wchar_t dd[MAX_PATH] = L""; GetEnvironmentVariableW(L"DESK_DIR", dd, MAX_PATH); wchar_t data[MAX_PATH] = L""; GetEnvironmentVariableW(L"DB3_DATA", data, MAX_PATH);
        if (*dd && *data) {
            Settings keep = S; ws keepId = ThemeIdNow(), shared = ws(dd) + L"\\theme.txt"; std::string before; bool had = ReadAll(DataPath(L"settings.json"), before);
            DeleteFileW(shared.c_str()); DeleteFileW((ws(dd) + L"\\theme-deskbar.txt").c_str());
            auto wears = [&](const char* json, bool forget = true) { if (forget) DeleteFileW(shared.c_str()); WriteAtomic(DataPath(L"settings.json"), json); S.theme.clear(); SetTheme(L""); LoadSettings(); return ws(CurrentTheme().id); };
            wchar_t was[16] = L""; GetEnvironmentVariableW(L"DESK_APPS_LIGHT", was, 16); SetEnvironmentVariableW(L"DESK_APPS_LIGHT", L"1");
            ws light = wears("{}"); SetEnvironmentVariableW(L"DESK_APPS_LIGHT", L"0"); ws kept = wears("{}", false), bar410 = wears("{\"Theme\": \"blue\"}");
            ws drawerDir = ws(dd).substr(0, ws(dd).find_last_of(L'\\')) + L"\\DeskDrawer", drawerFile = drawerDir + L"\\settings.json", black, teal;
            if (!FileExists(drawerFile)) {   // DeskDrawer 4.10 saved "black" unasked: not a choice; another colour there is
                CreateDirectoryW(drawerDir.c_str(), nullptr); SetEnvironmentVariableW(L"DESK_APPS_LIGHT", L"1");
                WriteAtomic(drawerFile, "{\"Theme\": \"black\"}"); black = wears("{}"); WriteAtomic(drawerFile, "{\"Theme\": \"teal\"}"); teal = wears("{}");
                DeleteFileW(drawerFile.c_str()); RemoveDirectoryW(drawerDir.c_str()); SetEnvironmentVariableW(L"DESK_APPS_LIGHT", L"0");
            }
            ws fresh = wears("{}"), saved = wears("{\"Theme\": \"teal\"}"); ws mine = wears("{\"Theme\": \"custom:200:40\"}"); float g = ThemeGrad(); float hue = CurrentTheme().hue;
#ifndef PINK
            check(L"colours: a fresh folder starts in Dark, a saved colour is kept", fresh == L"dark" && saved == L"teal" && mine == L"custom" && hue == 200 && g == 40, fresh + L" " + saved + L" " + mine);
            check(L"first colour: Windows' app mode once, then remembered; a 4.10 choice stays, DeskDrawer's own black is not one", light == L"light" && kept == L"light" && bar410 == L"blue" && black == L"light" && teal == L"teal", light + L" " + kept + L" " + bar410 + L" " + black + L" " + teal);
#endif
            SetEnvironmentVariableW(L"DESK_APPS_LIGHT", *was ? was : nullptr); DeleteFileW(shared.c_str());
            if (had) WriteAtomic(DataPath(L"settings.json"), before); else DeleteFileW(DataPath(L"settings.json").c_str());
            S = keep; SetTheme(keepId);
        }
    }
    {   // one colour for every app, or each app its own: the files DeskDrawer and DeskTune read the same way (here in the test's own folder, never the real one)
        wchar_t dd[MAX_PATH] = L""; GetEnvironmentVariableW(L"DESK_DIR", dd, MAX_PATH); ws dir = dd;
        auto clean = [&] { DeleteFileW((dir + L"\\theme.txt").c_str()); for (const wchar_t* a : {L"deskbar", L"deskmode", L"deskdrawer", L"desktune"}) DeleteFileW((dir + L"\\theme-" + a + L".txt").c_str()); };
        if (dir.empty()) check(L"shared colours: the test has its own folder", false, L"DESK_DIR not set");
        else {
            clean(); std::vector<std::pair<const wchar_t*, bool>> r;
            ThemeSet(L"deskbar", L"teal");
            r.push_back({L"one colour: every app wears it", !ThemesSeparate() && ThemeOf(L"") == L"teal" && ThemeOf(L"deskdrawer") == L"teal" && ThemeOf(L"desktune") == L"teal" && FileExists(dir + L"\\theme.txt")});
            ThemesSetSeparate(true);
            r.push_back({L"separate: each app starts from the suite's colour", ThemesSeparate() && ThemeOf(L"deskdrawer") == L"teal" && ThemeOf(L"desktune") == L"teal" && FileExists(dir + L"\\theme-desktune.txt")});
            ThemeSet(L"deskdrawer", L"custom:120:40");
            r.push_back({L"separate: one app's colour leaves the others alone", ThemeOf(L"deskdrawer") == L"custom:120:40" && ThemeOf(L"deskbar") == L"teal" && ThemeOf(L"desktune") == L"teal" && ThemeOf(L"") == L"teal"});
            ThemesSetSeparate(false);
            r.push_back({L"one colour again: the bar's, and the apps' own files are gone", !ThemesSeparate() && ThemeOf(L"") == L"teal" && ThemeOf(L"deskdrawer") == L"teal" && !FileExists(dir + L"\\theme-deskdrawer.txt")});
            WriteAtomic(dir + L"\\theme.txt", "  pink\r\n"); WriteAtomic(dir + L"\\theme-desktune.txt", std::string(300, 'x'));
            r.push_back({L"a colour file with spaces and a line end is read; a broken one is ignored", ThemeOf(L"deskbar") == L"pink" && ThemeOf(L"desktune") == L"pink"});
            clean(); ws bad; for (auto& [n, ok] : r) if (!ok) bad += ws(n) + L"; ";
            check(L"shared colours: one for all, or each app its own", bad.empty(), bad);
        }
    }
    {   // screens and scaling, on pretend layouts: the test machine has one screen at 100%, so the mixed set-ups are described here and the same code that places the bar is asked about them
        auto M = [](int l, int t, int r, int b, float sc, const wchar_t* dev, bool prim) { Mon m{}; m.bounds = {l, t, r, b}; m.work = m.bounds; m.scale = sc; m.device = dev; m.primary = prim; return m; };
        auto R = [](const RECT& r) { return Fmt(L"%d,%d,%d,%d", (int)r.left, (int)r.top, (int)r.right, (int)r.bottom); };
        auto inside = [](const RECT& in, const RECT& out) { return in.left >= out.left && in.top >= out.top && in.right <= out.right && in.bottom <= out.bottom && in.right > in.left && in.bottom > in.top; };
        // docked: the Surface (2736 x 1824 at 200%) LEFT of the main LG (2560 x 1440 at 100%), so the second screen has negative coordinates and the leftmost screen is not the main one
        std::vector<Mon> docked{M(-2736, 0, 0, 1824, 2.f, L"\\\\.\\DISPLAY2", false), M(0, 0, 2560, 1440, 1.f, L"\\\\.\\DISPLAY1", true)};
        check(L"screens: the main screen is the primary one, not the leftmost", MainMonIndex(docked) == 1 && MainMonIndex({docked[1], docked[0]}) == 0 && MainMonIndex({M(0, 0, 10, 10, 1, L"a", false)}) == 0);
        {   // the bar's own height on each screen, at every scaling Windows offers, flush with that screen's bottom edge and as wide as it
            bool ok = true; ws bad;
            for (float sc : {1.f, 1.25f, 1.5f, 1.75f, 2.f, 2.25f, 2.5f, 3.f, 3.5f}) for (auto& m : docked) {
                RECT b = BarRectOn(m.bounds, sc, false), w = BarWorkAreaOn(m.bounds, sc); int h = BarHeightFor(sc);
                bool good = h == (int)lroundf(48 * sc) && b.left == m.bounds.left && b.right == m.bounds.right && b.bottom == m.bounds.bottom && b.top == m.bounds.bottom - h
                    && w.top == m.bounds.top && w.left == m.bounds.left && w.right == m.bounds.right && w.bottom == b.top;
                if (!good) { ok = false; bad += Fmt(L"%.2f: bar %s work %s | ", sc, R(b).c_str(), R(w).c_str()); }
            }
            check(L"bar: own height per scaling, on the bottom edge of its own screen (second screen left of the main one)", ok && BarHeightFor(1.25f) == 60 && BarHeightFor(1.75f) == 84, bad);
            RECT above = BarRectOn({0, -1080, 1920, 0}, 1.5f, false), devTop = BarRectOn(docked[0].bounds, 2.f, true);
            check(L"bar: a screen above the main one, and the developer bar on top", above.top == -72 && above.bottom == 0 && devTop.top == 0 && devTop.bottom == 96 && devTop.left == -2736, R(above) + L" | " + R(devTop));
        }
        {   // any change to the screens must be seen as one (that is what rebuilds the bars); the order Windows lists them in is not a change
            ws a = MonSignatureOf(docked);
            auto changed = [&](std::vector<Mon> v) { return MonSignatureOf(v) != a; };
            std::vector<Mon> dpi = docked; dpi[0].scale = 1.5f;
            std::vector<Mon> moved = docked; moved[0].bounds = {0, -1824, 2736, 0};
            std::vector<Mon> added = docked; added.push_back(M(2560, 0, 4480, 1080, 1.25f, L"\\\\.\\DISPLAY3", false));
            std::vector<Mon> mainSwap = docked; mainSwap[0].primary = true; mainSwap[1].primary = false;
            check(L"screens: scaling changed, screen moved, added, removed, main screen switched are all seen",
                changed(dpi) && changed(moved) && changed(added) && changed({docked[1]}) && changed({}) && changed(mainSwap) && !changed({docked[1], docked[0]}), a);
        }
        {   // Start and Quick Settings on the second screen at 200%, and on a small 1280 x 800 tablet at 150%: inside that screen's work area, 12 units from its edges
            RECT wk = BarWorkAreaOn(docked[0].bounds, 2.f), st = FlyoutRectOn(wk, docked[0].bounds, 2.f, 640, 720, false), qs = FlyoutRectOn(wk, docked[0].bounds, 2.f, 380, 5000, true);
            check(L"panels: Start on the second screen at 200% sits in its corner", inside(st, wk) && st.left == wk.left + 24 && st.bottom == wk.bottom - 24 && st.right - st.left == 1280 && st.bottom - st.top == 1440, R(st) + L" in " + R(wk));
            check(L"panels: a too-tall Quick Settings is cut to the screen, right-aligned", inside(qs, wk) && qs.right == wk.right - 24 && qs.top == wk.top + 24 && qs.bottom == wk.bottom - 24, R(qs) + L" in " + R(wk));
            RECT tw = BarWorkAreaOn({0, 0, 1280, 800}, 1.5f), ts = FlyoutRectOn(tw, {0, 0, 1280, 800}, 1.5f, 640, 2000, false);
            check(L"panels: a 1280 x 800 tablet at 150% keeps Start on screen", inside(ts, tw), R(ts) + L" in " + R(tw));
        }
        {   // the settings window's first size and place: centred, and never bigger than the screen (980 units at 150% is 1470 px, wider than a 1280 px tablet)
            struct { RECT work; float sc; } cases[] = {{{0, 0, 1280, 752}, 1.5f}, {{0, 0, 1920, 1032}, 2.25f}, {{-2736, 0, 0, 1728}, 2.f}, {{0, 0, 2560, 1392}, 1.f}, {{0, -1080, 1920, -48}, 1.25f}};
            bool ok = true; ws d; for (auto& c : cases) { RECT r = SettingsRectOn(c.work, c.sc); int cx = (r.left + r.right) / 2 - (c.work.left + c.work.right) / 2; if (!inside(r, c.work) || std::abs(cx) > 1) { ok = false; d += R(r) + L" in " + R(c.work) + L" | "; } }
            RECT big = SettingsRectOn({0, 0, 2560, 1392}, 1.f);
            check(L"settings window: fits and is centred on every screen", ok && big.right - big.left == 980 && big.bottom - big.top == 860, d.empty() ? R(big) : d);
        }
    }
    {   // a scaling change (WM_DPICHANGED, sent here by hand as Windows would when the window crosses to a 200% screen): the settings window takes the suggested size, the bar-like windows do not
        Wnd follow, self; follow.followDpi = true;
        follow.Create(WS_EX_TOOLWINDOW, WS_POPUP, -32000, 100, 300, 200); self.Create(WS_EX_TOOLWINDOW, WS_POPUP, -32000, 400, 300, 200);
        RECT sug{-31990, 120, -31990 + 600, 120 + 400}, a{}, b{};
        if (follow.hwnd && self.hwnd) { SendMessageW(follow.hwnd, WM_DPICHANGED, MAKEWPARAM(192, 192), (LPARAM)&sug); SendMessageW(self.hwnd, WM_DPICHANGED, MAKEWPARAM(192, 192), (LPARAM)&sug); GetWindowRect(follow.hwnd, &a); GetWindowRect(self.hwnd, &b); }
        check(L"scaling change: a window you move takes the size Windows suggests, one that places itself stays", EqualRect(&a, &sug) && b.right - b.left == 300 && b.bottom - b.top == 200 && b.top == 400,
            Fmt(L"%d,%d,%d,%d | %d,%d,%d,%d", (int)a.left, (int)a.top, (int)a.right, (int)a.bottom, (int)b.left, (int)b.top, (int)b.right, (int)b.bottom));
    }
    {   // DeskMode's "how it was" survives a restart
        DockSnap a{{{L"\\\\.\\DISPLAY1", 60}, {L"\\\\.\\DISPLAY2", 144}}, 0, 1}, b;
        check(L"DeskMode: the state saved before docking reads back the same; an empty file doesn't", DockSnapParse(DockSnapText(a), b) && b.rates == a.rates && b.mode == 0 && b.saver == 1 && !DockSnapParse("", b));
    }
    {   // Go easy on unplug: only a real change of power source acts, plugging in puts back only what nobody changed, and the dock's way back keeps the screen easy
        check(L"unplug: starting up never goes easy; unplugging does only with the switch on; plugging in puts back",
              EasyWant(-1, false, true) == 0 && EasyWant(1, false, true) == 1 && EasyWant(1, false, false) == 0 && EasyWant(0, true, false) == -1 && EasyWant(-1, true, true) == -1 && EasyWant(0, false, true) == 0);
        DockSnap before{{{L"A", 120}}, 1, 0}, set{{{L"A", 60}}, 0, 1}, b2, s2;
        DockSnap u = EasyUndo(before, set, set), hand = EasyUndo(before, set, {{{L"A", 90}}, 2, 1});
        check(L"unplug: untouched goes back, a hand change stays", u.rates == before.rates && u.mode == 1 && u.saver == 0 && hand.rates.empty() && hand.mode == -1 && hand.saver == 0);
        check(L"unplug: the state before survives a restart", EasyParse(EasyText(before, set), b2, s2) && b2.rates == before.rates && b2.mode == 1 && s2.rates == set.rates && s2.saver == 1 && !EasyParse("", b2, s2));
        DockSnap dock{{{L"A", 144}, {L"B", 60}}, 2, 1}, keep = before; EasyKeep(keep, set, dock);
        check(L"unplug + undock: the built-in screen stays easy and goes back to the pre-dock rate later", dock.rates.size() == 1 && dock.rates[0].first == L"B" && dock.saver == -1 && dock.mode == 2 && keep.rates[0].second == 144 && keep.saver == 1 && keep.mode == 1);
    }
    {   // game presets and evenings, on a pretend PC: clock, screens, processes, power
        struct Pc { std::map<DWORD, ws> procs; bool full = false; int hz = 60, mode = 0, saver = 1, night = 0, changes = 0; bool fsOnRead = false, fsOnRates = false; std::map<ws, int> br{{L"Built-in screen", 80}}; } pc;
        AutoIo io; io.dir = DataDir();
        io.processes = [&] { return pc.procs; }; io.fullGame = [&] { return pc.full; };
        io.screens = [&] { ScreenMode s; s.device = L"D1"; s.name = L"Built-in screen"; s.internal = true; s.hz = pc.hz; s.rates = {60, 144}; return std::vector<ScreenMode>{s}; };
        io.onAc = [] { return true; }; io.mode = [&](bool) { return pc.mode; }; io.setMode = [&](bool, int m) { pc.mode = m; pc.changes++; };
        io.saver = [&] { return pc.saver; }; io.setSaver = [&](bool v) { pc.saver = v; pc.changes++; };
        io.setRates = [&](const std::vector<std::pair<ws, int>>& w) { if (pc.fsOnRates) { pc.full = true; return; } pc.hz = w[0].second; pc.changes++; };   // fsOnRates: a game covers the screen just as the rates would change
        io.bright = [&] { if (pc.fsOnRead) pc.full = true; return pc.br; };   /* fsOnRead: the game goes full screen during the slow DDC read */ io.setBright = [&](const ws& k, int v) { pc.br[k] = v; };
        io.night = [&] { return pc.night; }; io.setNight = [&](bool v) { pc.night = v; };
        auto fresh = [&] { DeleteFileW((io.dir + L"\\game-before.txt").c_str()); DeleteFileW((io.dir + L"\\evening.txt").c_str()); pc = Pc{}; };
        std::vector<GamePreset> pr{{L"game.exe", 0, 0, 2, 0, 50}, {L"other.exe", 60, 60, 1, -1, 30}};
        GamePreset back; check(L"preset: reads back from settings; junk doesn't", GamePresetParse(GamePresetText(pr[0]), back) && back.exe == L"game.exe" && back.bright == 50 && back.mode == 2 && !GamePresetParse(L"x|1", back) && GamePresetParse(L"g.exe|0|0|2|0|500", back) && back.bright == 100);
        auto step = [&](std::set<DWORD> old = {}) { GameStep(io, pr, old); };
        fresh(); pc.procs = {{7, L"game.exe"}}; step();
        check(L"preset: applied when the game starts", pc.hz == 144 && pc.mode == 2 && pc.saver == 0 && pc.br[L"Built-in screen"] == 50);
        pc.full = true; pc.procs.clear(); step(); step(); int held = pc.hz; pc.full = false; step();
        check(L"preset: put back when it closes, never under a full-screen game", held == 144 && pc.hz == 60 && pc.mode == 0 && pc.saver == 1 && pc.br[L"Built-in screen"] == 80 && !FileExists(io.dir + L"\\game-before.txt"));
        fresh(); pc.full = true; pc.procs = {{7, L"game.exe"}}; step();
        check(L"preset: a game already full screen keeps rate and power", pc.changes == 0 && pc.br[L"Built-in screen"] == 50);
        fresh(); pc.procs = {{7, L"game.exe"}}; step({7});
        check(L"preset: a game already running when watching began keeps rate and power", pc.changes == 0);
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); pc.procs[8] = L"other.exe"; int before = pc.changes; step();
        bool left = pc.changes == before && pc.hz == 144; pc.procs.erase(7); step(); step(); bool still = pc.hz == 144; pc.procs.clear(); step({}); step();
        check(L"preset: a second game changes no rates and the first way back survives", left && still && pc.hz == 60 && pc.mode == 0 && pc.br[L"Built-in screen"] == 80);
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); pc.mode = 1; pc.br[L"Built-in screen"] = 65; step({7}); pc.procs.clear(); step(); step();
        check(L"preset: what was changed by hand stays; a restart mid-game keeps the way back", pc.mode == 1 && pc.br[L"Built-in screen"] == 65 && pc.hz == 60 && pc.saver == 1);
        fresh(); pc.procs = {{7, L"game.exe"}}; step({7}); bool none = !PresetHoldsPower(io.dir);
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); bool holds = PresetHoldsPower(io.dir); pc.procs.clear(); step(); step();   // from 60 Hz, saver on: as an unplug leaves it
        check(L"unplug + preset game: the put-back waits for the game to close, then finds what the unplug set", none && holds && !PresetHoldsPower(io.dir) && pc.hz == 60 && pc.mode == 0 && pc.saver == 1);

        check(L"evening: 20:00 to 07:00 runs over midnight", EveningOn(1200, 1200, 420) && EveningOn(0, 1200, 420) && !EveningOn(420, 1200, 420) && !EveningOn(1199, 1200, 420) && !EveningOn(5, 60, 60)
              && EveningEdge(1440 + 60, 1200, 420) == 1200 && EveningEdge(1440 + 500, 1200, 420) == 1440 + 420);
        auto eve = [&](long long now, bool on = true) { return EveningStep(io, on, now, 1200, 420, 40); };
        fresh(); eve(1201);
        check(L"evening: dimmed and night light on", pc.br[L"Built-in screen"] == 40 && pc.night == 1);
        pc.br[L"Built-in screen"] = 70; pc.night = 0; eve(1300); eve(1440 + 100);
        check(L"evening: applied once, a hand change is left alone (also after a restart)", pc.br[L"Built-in screen"] == 70 && pc.night == 0);
        eve(1440 + 421);
        check(L"evening: the morning puts it back", pc.br[L"Built-in screen"] == 80 && pc.night == 0 && !FileExists(io.dir + L"\\evening.txt"));
        fresh(); eve(1201); pc.br.clear(); bool waits = !eve(1440 + 421); pc.br[L"Built-in screen"] = 40; eve(1440 + 600);
        check(L"evening: a screen away in the morning is put back when it returns", waits && pc.br[L"Built-in screen"] == 80 && pc.night == 0);
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); eve(1201); pc.procs.clear(); step(); step(); int during = pc.br[L"Built-in screen"]; eve(1440 + 421);
        check(L"evening during a game: the game leaves the evening value, the morning gets the day one", during == 40 && pc.br[L"Built-in screen"] == 80);
        fresh(); eve(1201); eve(1202, false);
        check(L"evening: switching it off puts things back", pc.br[L"Built-in screen"] == 80 && pc.night == 0);
        fresh(); pc.procs = {{7, L"game.exe"}}; pc.fsOnRead = true; step();
        check(L"preset: a game that goes full screen while the brightness is read keeps rate and power", pc.changes == 0 && pc.br[L"Built-in screen"] == 50);
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); pc.procs.clear(); pc.fsOnRates = true; step(); step(); pc.fsOnRates = false; pc.full = false; step(); step();
        check(L"preset: a full-screen game arriving during the put-back does not lose the screen rate", pc.hz == 60);
        { fresh(); std::set<DWORD> old{7}; GameStep(io, pr, old); pc.procs = {{7, L"game.exe"}}; GameStep(io, pr, old);
          check(L"preset: a new game that got the process number of a closed program is still new", pc.hz == 144); }
        fresh(); pc.procs = {{7, L"game.exe"}}; step(); EveningStep(io, true, 1201, 1200, 420, 50); pc.procs.clear(); step(); step();
        check(L"evening during a game, same brightness as the preset: the game does not undo the evening", pc.br[L"Built-in screen"] == 50);
        fresh(); pc.br[L"Built-in screen"] = 100; eve(1201); { auto bright = pr; bright[0].bright = 100; std::set<DWORD> none; pc.procs = {{7, L"game.exe"}}; GameStep(io, bright, none); eve(1440 + 421); pc.procs.clear(); GameStep(io, bright, none); GameStep(io, bright, none); }
        check(L"morning during a game: closing it does not bring the evening brightness back", pc.br[L"Built-in screen"] == 100);
        fresh();
    }
    {   // the battery icon's three states look different: on battery, charging, plugged in but not charging
        auto look = [](BYTE line, BYTE flag) { SYSTEM_POWER_STATUS s{}; s.ACLineStatus = line; s.BatteryFlag = flag; s.BatteryLifePercent = 60; BattGlyph f(0, 16); Glyph o(0, 16); BattShow(&f, &o, BattFrom(s));
            return std::tuple{(int)f.ch, f.plug, o.visible, f.col.g > f.col.r && f.col.g > f.col.b}; };
        auto battery = look(0, 0), charging = look(1, 8), held = look(1, 0);
        check(L"battery icon: on battery is plain, charging has the green bolt, plugged in but not charging has the plug",
            battery == std::tuple{0xEBA6, false, false, false} && charging == std::tuple{0xEBB1, false, true, true} && held == std::tuple{0xEBA6, true, false, false});
    }
    {   // charging can start between two layouts: the white outline must be in place at once, not only after something else redraws the bar
        Wnd w; w.Create(WS_EX_TOOLWINDOW, WS_POPUP, -32000, 100, 200, 80);
        auto* root = new View(); auto* st = MkBox(root, Lay::Overlay); st->fw = 20; st->fh = 20; st->ha = Al::Center; st->va = Al::Center;
        auto* f = st->Add(new BattGlyph(0xEBA0, 16)); auto* o = MkGlyph(st, 0xEBA0, 16); w.SetRoot(root);
        BattState b; b.present = true; b.pct = 38; BattShow(f, o, b); w.Layout();   // on battery, laid out
        /*SHOT1*/
        b.ac = b.charging = true; BattShow(f, o, b); if (w.needLayout) w.Layout();   // the charger starts charging: only what BattShow itself asks for
        const Rf at = o->rc;   // where the outline is drawn from, before anything else lays the bar out
        /*SHOT2*/
        check(L"battery icon: the white outline is in place the moment charging starts", o->visible && at.w() > 0 && at.l == f->rc.l && at.t == f->rc.t, Fmt(L"outline %.0fx%.0f at %.0f,%.0f, fill at %.0f,%.0f", at.w(), at.h(), at.l, at.t, f->rc.l, f->rc.t));
        w.Destroy();
    }
    {   // a small charger under load flips the charging flag: the icon must not flip with it
        ChargeHold h; auto at = [&](bool ac, bool flag, int sec) { return (int)h.Step(ac, flag, 1000 + sec * 1000ull); };
        std::string got; for (auto [ac, flag, sec] : {std::tuple{true, false, 0}, {true, true, 2}, {true, true, 3}, {true, false, 4}, {true, true, 6}, {true, false, 9}, {true, true, 10}, {true, true, 39}, {true, true, 40}, {false, false, 41}, {true, true, 42}}) got += std::to_string(at(ac, flag, sec));
        check(L"battery icon: green as soon as charging starts, and no blinking while the flag flips", got == "01100000101", Widen(got));
    }
    {   // USB drives: a drive that hangs holds up neither the caller nor the other drives, and no threads pile up behind it
        static std::atomic<int> slowLooks{0}; static std::atomic<bool> answer{false}; auto* u = new UsbList();   // left alive: its threads are its own
        u->list = [] { return std::vector<UsbPart>{{L'E', 1, L"Reader", L"Generic Reader"}, {L'F', 2, L"Stick", L"Acme Stick"}}; };
        u->media = [](wchar_t c) { if (c == L'E') { ++slowLooks; while (!answer) Sleep(10); return UsbMedia{L"SLOW", 1, 2}; } return UsbMedia{L"FAST", 3, 4}; };   // E: hangs until the test lets it answer
        auto wait = [u](auto done) { for (int i = 0; i < 1000; i++) { auto d = u->Get(); if (done(d)) return d; Sleep(10); } return u->Get(); };
        uint64_t t0 = GetTickCount64(); for (int i = 0; i < 20; i++) u->Refresh(); uint64_t asked = GetTickCount64() - t0;
        wait([](auto& d) { return d.size() == 2 && d[1].name == L"FAST" && slowLooks > 0; }); for (int i = 0; i < 20; i++) u->Refresh(); Sleep(200); auto mid = u->Get(); int looks = slowLooks;
        answer = true; auto late = wait([](auto& d) { return d.size() == 2 && d[0].name == L"SLOW" && slowLooks == 2; });
        check(L"usb drives: asking never waits for a hung drive", asked < 1000, Fmt(L"%llu ms", asked));
        check(L"usb drives: a hung drive is listed, the others are complete, and it is asked only once", mid.size() == 2 && mid[0].name == L"Reader" && mid[1].name == L"FAST" && mid[1].total == 4 && looks == 1, Fmt(L"%zu drives, %d looks", mid.size(), looks));
        check(L"usb drives: its name and size arrive when it answers, and it is asked once more for what came in meanwhile", slowLooks == 2 && late.size() == 2 && late[0].name == L"SLOW" && late[0].total == 2 && late[0].letters == L"E:");
    }
    {   // card reader slots: an empty one is not a drive. D: says so at once, E: only after a while, F: holds a card, G: one Windows can't read, H: a disk
        static std::atomic<bool> answer{false}, card{false}, hold{false}; static std::atomic<int> waiting{0};
        auto parts = [](std::initializer_list<wchar_t> ls) { std::vector<UsbPart> v; for (wchar_t c : ls) v.push_back({c, c == L'G' ? 2u : c == L'H' ? 3u : 1u, L"Reader", L"Generic Reader", c != L'H'}); return v; };
        auto media = [](wchar_t c) {
            if (c == L'E') { ++waiting; while (!answer) Sleep(10); return UsbMedia{L"", 0, 0, ERROR_IO_DEVICE}; }
            if (c == L'D') { bool in = card; ++waiting; while (hold) Sleep(10); return in ? UsbMedia{L"CARD", 1, 2} : UsbMedia{L"", 0, 0, ERROR_NOT_READY}; }
            if (c == L'F') return UsbMedia{L"CARD", 3, 4};
            return UsbMedia{L"", 0, 0, c == L'G' ? (DWORD)ERROR_UNRECOGNIZED_VOLUME : (DWORD)ERROR_IO_DEVICE};
        };
        auto names = [](UsbList* u) { ws s; for (auto& d : u->Get()) s += d.letters; return s; };
        auto until = [](auto ok) { for (int i = 0; i < 500 && !ok(); i++) Sleep(10); return ok(); };
        auto* u = new UsbList(); u->list = [parts] { return parts({L'D', L'E', L'F', L'G', L'H'}); }; u->media = media;   // left alive, as above
        u->Refresh(); bool early = until([&] { return names(u) == L"F:G:H:" && waiting >= 2; });
        answer = true; Sleep(100); ws after = names(u);
        check(L"usb slots: empty ones are not listed, also while they are still being asked; a card, an unreadable card and a disk are", early && after == L"F:G:H:", after);
        auto* e = new UsbList(); e->list = [parts] { return parts({L'D', L'E'}); }; e->media = media;
        std::atomic<int>* shown = new std::atomic<int>(0); e->changed = [e, shown, names] { if (!names(e).empty()) ++*shown; };
        waiting = 0; e->Refresh(); until([&] { return waiting >= 2; }); Sleep(100);
        check(L"usb slots: a reader with only empty slots lists nothing, so the icon never comes up", *shown == 0 && names(e).empty(), names(e));
        card = true; e->Refresh(); bool in = until([&] { return names(e) == L"D:"; });
        e->Gone(1u << 3); ws out = names(e);
        hold = true; waiting = 0; e->Refresh(); until([&] { return waiting >= 2; }); e->Gone(1u << 3); hold = false; Sleep(150);
        check(L"usb slots: a card shows up when it goes in and leaves at once when it comes out, also with an answer about it still on the way", in && out.empty() && names(e).empty(), Fmt(L"%d %s %s", in, out.c_str(), names(e).c_str()));
    }
    {   // card reader: only the card is released. D: and E: are one reader's slots, F: a stick, G: a one-slot reader, H: a disk in a two-bay box
        std::vector<UsbPart> v{{L'D', 1, L"", L"MassStorageClass", true, 1}, {L'E', 1, L"", L"MassStorageClass", true, 2}, {L'F', 2, L"", L"Acme Stick", true, 3},
                               {L'G', 3, L"", L"Generic SD/MMC", true, 4}, {L'H', 4, L"", L"Box", false, 5}, {L'I', 4, L"", L"Box", false, 6}};
        MarkCards(v); std::string got; for (auto& p : v) got += p.card ? '1' : '0';
        check(L"card eject: a reader's slots are told from a stick and a disk", got == "110100", Widen(got));
        std::vector<UsbPart> other{{L'D', 1, L"", L"SD32G", true, 1, false, true},                                  // a laptop's own slot
                               {L'E', 2, L"", L"Generic STORAGE DEVICE", true, 2, false, false, L"USB2.0 Card Reader"},   // one slot, only the USB name says so
                               {L'F', 3, L"", L"Generic STORAGE DEVICE", true, 3, false, false, L"USB Mass Storage"},     // says nothing: treated as a stick
                               {L'G', 4, L"", L"Big Stick", false, 4}, {L'H', 4, L"", L"Big Stick", false, 4}};   // a stick that calls itself fixed, two partitions
        MarkCards(other); got.clear(); for (auto& p : other) got += p.card ? '1' : '0';
        check(L"card eject: on other PCs too, built-in slots and one-slot readers are cards, sticks are not", got == "11000", Widen(got));
        ws f = DataPath(L"cardread.bin"); std::string bytes(65536, 'x'); HANDLE h = CreateFileW(f.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr); DWORD put = 0; WriteFile(h, bytes.data(), (DWORD)bytes.size(), &put, nullptr); CloseHandle(h);
        DWORD read = CardReadError(f.c_str(), bytes.size()), missing = CardReadError((f + L".none").c_str(), 0); DeleteFileW(f.c_str());
        check(L"card read: a real read past the cache works, and what can't be opened counts as unknown", put == bytes.size() && read == 0 && missing == 0, Fmt(L"%u %u", read, missing));
        check(L"card read: a reader that says the card is gone hides it, a card it can't make sense of stays", UsbNoMedium(21) && UsbNoMedium(34) && UsbNoMedium(1117) && !UsbNoMedium(5) && !UsbNoMedium(23) && !UsbNoMedium(995) && !UsbNoMedium(1005));
        static std::atomic<bool> in{true}; static std::atomic<int> looks{0}; auto* u = new UsbList();   // left alive: its threads are its own
        u->list = [] { std::vector<UsbPart> p{{L'D', 1, L"", L"Reader", true, 1}, {L'E', 1, L"", L"Reader", true, 2}}; MarkCards(p); return p; };
        u->media = [](wchar_t) { ++looks; return in ? UsbMedia{L"CARD", 1, 2} : UsbMedia{L"", 0, 0, ERROR_NOT_READY}; };
        auto names = [u] { ws s; for (auto& d : u->Get()) s += d.letters + (d.slot ? L"*" : L""); return s; };
        auto until = [](auto ok) { for (int i = 0; i < 500 && !ok(); i++) Sleep(10); return ok(); };
        u->Refresh(); bool both = until([&] { return names() == L"D:*E:*"; });
        check(L"card eject: each card is its own entry", both, names());
        u->Ejected(1u << 4); ws after = names(); Sleep(100); int before = looks; u->Refresh(); until([&] { return looks > before; }); Sleep(100);
        check(L"card eject: the released slot leaves the list at once and is not looked into again, the other stays", after == L"D:*" && names() == L"D:*" && looks == before + 1, Fmt(L"%s / %s, %d looks", after.c_str(), names().c_str(), looks - before));
        u->Arrived(1u << 4); u->Refresh(); bool back = until([&] { return names() == L"D:*E:*"; });
        check(L"card eject: putting a card in brings the slot back", back, names());
        {   // asked again while a look is still waiting, then released: that second look must not happen
            static std::atomic<bool> gate{false}; static std::atomic<int> asks{0}; auto* q = new UsbList();   // left alive, as above
            q->list = [] { return std::vector<UsbPart>{{L'D', 1, L"", L"Reader", true}}; }; q->media = [](wchar_t) { asks++; for (int i = 0; i < 300 && !gate; i++) Sleep(10); return UsbMedia{L"CARD", 1, 2}; };
            q->Refresh(); for (int i = 0; i < 200 && asks < 1; i++) Sleep(10); q->Refresh(); Sleep(100); q->Ejected(1u << 3); gate = true; Sleep(200);
            check(L"card eject: a look queued before the release is not made after it", asks == 1 && q->Get().empty(), Fmt(L"%d", asks.load()));
        }

        std::string did; int busy = 0; bool ejects = true; CardOps o;
        o.lock = [&](wchar_t c) { did += 'L'; did += (char)c; if (c == L'E' && busy > 0) { --busy; return INVALID_HANDLE_VALUE; } return (HANDLE)(ULONG_PTR)c; };
        o.dismount = [&](HANDLE h) { did += 'M'; did += (char)(ULONG_PTR)h; return true; }; o.eject = [&](HANDLE) { did += 'J'; return ejects; };
        o.close = [&](HANDLE h) { did += 'C'; did += (char)(ULONG_PTR)h; }; o.wait = [&] { did += '.'; };
        bool ok = CardRelease(L"DE", o); check(L"card eject: everything is written out before the card is let go", ok && did == "LDLEMDMEJCDCE", Widen(did));
        did.clear(); busy = 2; ok = CardRelease(L"E", o); check(L"card eject: waits a little for whoever is still letting go", ok && did == "LE.LE.LEMEJCE", Widen(did));
        did.clear(); busy = 1000; ok = CardRelease(L"DE", o); check(L"card eject: a card in use stays mounted and is not reported safe", !ok && did.find('M') == std::string::npos && did.find('J') == std::string::npos && did.ends_with("CD"), Widen(did));
        did.clear(); busy = 0; ejects = false; check(L"card eject: a reader that refuses is not reported safe", !CardRelease(L"D", o), Widen(did));
    }
    {   // battery reminders: once per crossing, again only after it has moved back
        int said = 0; std::string got; for (auto [p, ac] : {std::pair{79, true}, {80, true}, {81, true}, {79, true}, {80, true}, {77, true}, {80, true}, {50, false}, {21, false}, {20, false}, {19, false}, {20, true}, {20, false}, {23, false}, {20, false}, {85, false}}) got += std::to_string(BatteryNudge(p, ac, said));
        check(L"battery reminders: 80% on the charger and 20% on battery, once per crossing", got == "0100001002000020", Widen(got));
        ws d; bool ok = BatteryToastSelfTest(d); check(L"battery reminders: the notification lands in Windows' list", ok, d);
    }
    {   // "Sound follows your desk" on a pretend clock, 2 s a look
        SoundDesk s; const ws none[2], fixed[2] = {L"", L"head"}; uint64_t t = 100000; const std::vector<ws> one{L"spk"}, two{L"spk", L"head"};
        auto run = [&](bool docked, const ws& def, const std::vector<ws>& have, int looks, const ws* pick = nullptr, bool hold = false) { ws to; for (int i = 0; i < looks; i++) { t += 2000; ws r = s.Step(docked, hold, def, have, pick ? pick : none, t); if (!r.empty()) to = r; } return to; };
        bool learnt = run(false, L"spk", one, 20).empty() && s.side == 0 && s.last[0] == L"spk";
        bool wait = run(true, L"spk", one, 4).empty() && s.side == 0 && run(true, L"spk", one, 1).empty() && s.side == 1;
        run(true, L"head", two, 20);
        bool back = run(false, L"head", two, 5) == L"spk"; run(false, L"spk", two, 1);
        bool late = run(true, L"spk", one, 7).empty() && run(true, L"spk", two, 1) == L"head" && run(true, L"head", two, 1).empty() && s.want.empty();
        check(L"sound follows desk: remembers each side, switches after 10 s, waits for a late device", learnt && wait && back && late && s.last[1] == L"head", Fmt(L"%d %d %d %d", learnt, wait, back, late));
        run(false, L"spk", one, 6); bool absent = run(true, L"spk", one, 60).empty() && s.want.empty() && s.last[1] == L"head";
        bool blip = run(false, L"spk", one, 3).empty() && run(true, L"spk", one, 3).empty() && s.side == 1;
        bool held = run(false, L"spk", one, 10, nullptr, true).empty() && s.side == 1;
        run(false, L"spk", one, 2); s.last[1] = L"old"; bool picked = run(true, L"spk", two, 5, fixed) == L"head";
        check(L"sound follows desk: absent device left alone, a blip or a full-screen game changes nothing, a chosen device wins", absent && blip && held && picked, Fmt(L"%d %d %d %d", absent, blip, held, picked));
        SoundDesk r; r.Parse(s.Text()); SoundDesk bad; bad.Parse("");
        check(L"sound follows desk: what is remembered reads back", r.side == s.side && r.last[0] == s.last[0] && r.last[1] == s.last[1] && bad.side == -1);
        s = {}; s.side = 0; s.last[1] = L"head"; run(true, L"spk", two, 2); s.hand = true; bool byHand = run(true, L"spk", two, 8).empty() && s.side == 1;   // hand: what SoundDeskUserPicked sets
        s = {}; s.side = 1; s.last[1] = L"head"; run(true, L"spk", two, 1); t += 3600000; run(true, L"spk", two, 1); bool slept = s.last[1] == L"head";
        s = {}; s.side = 0; s.last[1] = L"head"; int goes = 0; for (int i = 0; i < 40; i++) if (!run(true, L"spk", two, 1).empty()) goes++;
        check(L"sound follows desk: a hand pick before the switch stays, sleep is not use, a lost tug-of-war stops", byHand && slept && goes == 3 && s.want.empty(), Fmt(L"%d %d %d", byHand, slept, goes));
    }
    { Settings keep = S; S.soundFollow = true; S.soundDesk = L"{0.0}.{a}\tSpeakers (X)"; S.soundAway.clear(); SaveSettingsNow(); S = Settings(); LoadSettings();
      check(L"sound follows desk: the settings read back", S.soundFollow && S.soundDesk == L"{0.0}.{a}\tSpeakers (X)" && S.soundAway.empty() && SoundPickName(S.soundDesk) == L"X" && SoundPickName(L"") == L"The one I used there last"); S = keep; SaveSettingsNow(); }
    {   // restarts DeskBar asks for are not crashes (six colour changes in 3 minutes used to quit DeskBar); real crash loops still stop
        std::vector<uint64_t> a, b; bool restarts = false, crashes = false;
        for (int i = 0; i < 20; i++) restarts |= CrashLoop(a, 1000 + i, kExitRestart, false);
        for (int i = 0; i < 6; i++) crashes = CrashLoop(b, 1000 + i, i % 2 ? 3 : 0xC0000005, false);
        check(L"supervisor: asked-for restarts don't count, six crashes still stop the loop", !restarts && a.empty() && crashes);
    }
    check(L"supervisor: only a quit or a sign-out is left alone; a bar that was ended (code 0 or 1) or crashed comes back",
          SupervisorLeaves(kExitQuit, false, false) && SupervisorLeaves(0x40010004, false, false) && SupervisorLeaves(0xC000026B, false, false) && SupervisorLeaves(0, false, true)
          && !SupervisorLeaves(0, false, false) && !SupervisorLeaves(1, false, false) && !SupervisorLeaves(7, false, false) && !SupervisorLeaves(kExitRestart, false, false) && !SupervisorLeaves(kExitQuit, true, false));
    {   // borderless: the frame and place are remembered on the window (a restarted DeskBar can give them back), and a place that no longer exists comes back on screen
        HWND w = CreateWindowExW(WS_EX_TOOLWINDOW, L"STATIC", L"db3-borderless", WS_OVERLAPPEDWINDOW, 100, 100, 400, 300, nullptr, nullptr, nullptr, nullptr);
        HWND own = CreateWindowExW(WS_EX_TOOLWINDOW, L"STATIC", L"db3-frameless", WS_POPUP, 100, 100, 400, 300, nullptr, nullptr, nullptr, nullptr);
        MSG m; PeekMessageW(&m, nullptr, 0, 0, PM_NOREMOVE);   // or Windows calls this thread hung, and hung windows are left alone
        LONG_PTR st = GetWindowLongPtrW(w, GWL_STYLE); RECT a{}, b{}, c{};
        ToggleBorderless(w); bool bare = !(GetWindowLongPtrW(w, GWL_STYLE) & WS_CAPTION) && GetPropW(w, L"DB3.Style") && CanToggleBorderless(w);
        ToggleBorderless(w); GetWindowRect(w, &a); bool back = GetWindowLongPtrW(w, GWL_STYLE) == st && a.left == 100 && a.top == 100 && a.right == 500 && a.bottom == 400 && !GetPropW(w, L"DB3.Style");
        SetWindowPos(w, nullptr, -30000, -30000, 400, 300, SWP_NOZORDER | SWP_NOACTIVATE); GetWindowRect(w, &b); ToggleBorderless(w); ToggleBorderless(w); GetWindowRect(w, &c);
        check(L"borderless: frame and place come back, an unplugged screen's place comes back on screen, a game's own full screen is left to the game",
              bare && back && MonitorFromRect(&c, MONITOR_DEFAULTTONULL) && c.right - c.left == 400 && !CanToggleBorderless(own), Fmt(L"bare %d back %d was %d,%d now %d,%d", bare, back, (int)b.left, (int)b.top, (int)c.left, (int)c.top));
        DestroyWindow(w); DestroyWindow(own);
    }
    {   // screen layout: an unconfirmed switch is written down and goes back; a refused way back falls to one that shows a picture (pretend screens)
        auto real = g_layoutApply; std::vector<int> calls; g_layoutApply = [&](int id) { calls.push_back(id); return id != 8; };
        bool ok = LayoutRemember(4) && LayoutPending() == 4; LayoutGoBack(); ok = ok && calls == std::vector<int>{4} && !LayoutPending();
        calls.clear(); LayoutRemember(8); LayoutGoBack(); ok = ok && calls == std::vector<int>{8, 4} && !LayoutPending();
        calls.clear(); LayoutRemember(2); LayoutKeep(); LayoutGoBack(); ok = ok && calls.empty();
        calls.clear(); LayoutRemember(2); ok = ok && RunLayoutGuard() == 0 && calls == std::vector<int>{2} && !LayoutPending();   // overdue: the guard goes back
        g_layoutApply = [&](int) { return false; }; LayoutRemember(4); ok = ok && !LayoutGoBack() && LayoutPending() == 4; LayoutKeep();   // all refused (locked screen): the way back is kept
        g_layoutApply = real;
        check(L"layout: unconfirmed goes back, refused falls back, kept stays", ok);
    }
    {   // stay awake: the lid action is written down, set to nothing, and put back (pretend power plan)
        GUID a{1}, b{2}, cur = a; std::map<uint32_t, DWORD> lid{{1, 1}, {2, 2}};
        LidIo io{[&](GUID& s) { s = cur; return true; }, [&](const GUID& s, DWORD& v) { v = lid[s.Data1]; return true; }, [&](const GUID& s, DWORD v) { lid[s.Data1] = v; return true; }};
        ws f = DataPath(L"awake-test.txt"); DeleteFileW(f.c_str());
        AwakeLid(false, io, f); bool ok = lid[1] == 1 && !FileExists(f);
        AwakeLid(true, io, f); AwakeLid(true, io, f); ok = ok && lid[1] == 0 && FileExists(f);
        AwakeLid(false, io, f); ok = ok && lid[1] == 1 && !FileExists(f);
        AwakeLid(true, io, f); lid[1] = 3; AwakeLid(false, io, f); ok = ok && lid[1] == 3 && !FileExists(f);   // changed by hand: theirs stays
        lid[1] = 1; AwakeLid(true, io, f); cur = b; AwakeLid(true, io, f); ok = ok && lid[1] == 1 && lid[2] == 0;   // another power plan
        AwakeLid(false, io, f); ok = ok && lid[2] == 2 && !FileExists(f);
        lid[2] = 0; AwakeLid(true, io, f); ok = ok && !FileExists(f);   // already "do nothing": nothing to give back
        cur = a; lid[1] = 1; lid[2] = 2; AwakeLid(true, io, f); cur = b; auto read = io.get; io.get = [&](const GUID& s, DWORD& v) { return s.Data1 != 1 && read(s, v); };
        AwakeLid(true, io, f); ok = ok && lid[2] == 0; AwakeLid(false, io, f); ok = ok && lid[2] == 2 && !FileExists(f);   // the plan it was written down for is gone
        lid[2] = 2; AwakeLid(true, io, f); AwakeLid(false, io, f, true); ok = ok && lid[2] == 0 && FileExists(f); AwakeLid(false, io, f); ok = ok && lid[2] == 2 && !FileExists(f);   // no charger, monitor still there: left alone
        check(L"stay awake: the lid action is set and put back; a hand change stays; a plan change follows", ok);
    }
    { ws d; bool ok = TimersSelfTest(d); check(L"timer and stopwatch: counting, pause, typed lengths, survives a restart, Windows takes the alarm notification", ok, d); }
    { ws d; bool ok = ClockSelfTest(d); check(L"clock panel: fits, one height in every timer state, every button has a name", ok, d); }
    { ws d; bool ok = QuickMoreSelfTest(d); check(L"quick settings pages: do not disturb and VPN can be read (nothing is changed)", ok, d); }
    SnapSelfTest(check);
    { bool HooksStaleWinTest(ws& detail); ws d; bool ok = HooksStaleWinTest(d); check(L"snap layouts: a missed Windows key release never eats a typed Z, V or N", ok, d); }
    { bool PanelCloseSelfTest(ws& detail); ws d; bool ok = PanelCloseSelfTest(d); check(L"panels and bar: Alt+F4 closes a panel and never destroys it or the bar", ok, d); }
    out += Narrow(Fmt(L"%d failure(s)\r\n", fails)); WriteAtomic(outFile, out); return fails;
}
