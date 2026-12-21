## Desk 4.10

Fixes for the bar, docking and File Explorer replacement. DeskTune is unchanged.

**DeskBar**
- **Stubborn windows:** a window that will not stay above the bar (such as the Razer installer) is now moved at most 3 times in 30 seconds, instead of being fought for ever.
- **After starting:** the bar gets its space back faster, and its panels stay above the bar while that happens.
- **Win key:** if it could not be hooked, DeskBar keeps trying instead of leaving the key dead.
- **F11 in Minecraft:** only turned into borderless full screen when the borderless shortcut is actually there.
- **Tray icons:** clicks are no longer lost on icons that keep changing, and changed pictures show.
- **Bluetooth:** Forget removes only the device you picked, even when two share a name. A phone is no longer shown as a pen.
- **Search:** a date is no longer worked out as a sum.

**Docking (DeskMode)**
- Undocking puts the screens, power mode and Energy saver back, also after DeskBar restarted while docked.
- A full-screen video in a browser no longer stops docking from working.
- A refresh rate Windows refuses is no longer reported as done.
- Rates of every monitor are listed, and the note about the screen going dark matches your screens.
- Borderless full screen leaves the desktop, the taskbar and windows without a frame alone.

**DeskDrawer**
- **Delete and undo:** it now warns before deleting from a phone, USB stick or network folder, where there is no Recycle Bin. Undoing a move never puts a same-named file in the wrong place.
- **Cut and paste:** a stopped or failed move keeps the cut.
- **Phones:** a file edited from a phone is saved back to the phone.
- **Open / Save:** a missing name says "File not found" without Windows' own window, a name without its extension is found, and Save windows are recognised in any language.
- **No more freezing** on a slow or sleeping disk: Home, the path bar, preview and right-click no longer wait for it.
- **Alt+F4** now closes DeskDrawer instead of jumping into its path bar, so closing several apps quickly works.
- **Open with** uses DeskDrawer's own window from the right-click menu.
