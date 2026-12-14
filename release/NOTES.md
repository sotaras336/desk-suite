## Desk 4.7.2

Fixes for the bar on a second screen, DeskMode, and the mouse.

**DeskBar**
- **Second screen:** a window could end up hidden behind the bar on a second screen, and Windows' own taskbar kept flashing up. The bar now claims its space again properly, so windows stay above it. DeskBar also writes a few extra lines to its log to help track this down.
- **Pointer flicker:** the pointer no longer flickers back while you type with "Hide pointer while typing" on.
- **DeskMode:** Energy saver is now set to what the preset says, instead of sometimes flipping the wrong way.
- **DeskMode panel:** it no longer flickers when you press a button, and the switches slide smoothly.
- **Full-screen games:** the mouse stays on the game's screen while you play.

DeskDrawer and DeskTune are unchanged.
