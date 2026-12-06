## Desk 4.3

DeskBar and DeskDrawer changed (DeskTune is the same as before).

**DeskBar**
- **Touch resize:** if Windows ever leaves the bar sitting under a normal window, the bar now notices and puts itself back on top. That was what made a finger on the bottom edge of a maximized window resize the window instead of tapping the bar.
- **Full-screen games (Fortnite and friends):** DeskBar no longer fights a game that takes over a screen. It leaves the other screen's work area alone, so Windows' own taskbar stops popping up there every few seconds; it no longer carries the game to the other screen when the game changes the screen's resolution; Go max / Undo wait until a screen change has held for about 10 seconds, so a game's brief screen blip no longer changes both screens' modes; and the mouse stays on the game's screen instead of being pushed over to the other one.
- **F11 in Minecraft (and other GLFW games):** F11 switches to a borderless window instead of real full screen, so the monitor does not go dark for a moment each way. Turn it off in Desk settings > DeskMode > "F11 goes borderless in games".
- **Start and Win+V open on the screen the mouse is on**, not on the screen of the window you used last.
- **Live search:** a new file, or a folder moved into place with everything inside it, is found by search straight away, and is still found after DeskBar restarts. A newly installed, updated or removed app shows up in search and Start within seconds, without restarting DeskBar.

**DeskDrawer**
- Big photo folders zoom smoothly (Ctrl + wheel or pinch): only the pictures on screen are laid out, and sharper pictures load once you stop zooming.
- Previews load faster and no longer get stuck on a plain file icon when Windows is busy or the file is an online-only OneDrive file.

Checksums are in `SHA256SUMS.txt`.
