# Codex Cursor

Codex Cursor replaces your everyday Windows pointer with a recreation of the cursor Codex shows during Computer Use. It's a rounded arrowhead with a white outline and a black body, sitting in a soft blue glow. It squashes when you click, and stretches and leans when you move fast.

![The cursor at rest, pressed, moving, loading, and as the hand, I-beam, resize, move and crosshair shapes](assets/preview.png)

**Run:** build it with `scripts\build.ps1` (see [Build](#build)), then start `dist\CodexCursor.exe`. It's a single self-contained exe that needs no .NET install. A tray icon appears and the new cursor is on.

## Emergency off: **Ctrl + Alt + Shift + C**

This shortcut turns the overlay off and brings back your normal cursor immediately. A separate watchdog process watches the same keys, so it works even if the main app has frozen. A frozen app is then closed.

## Tray menu

Right-click the tray icon to open the menu. Left-click toggles the cursor on and off.

| Item | What it does |
|---|---|
| Enabled | Turns the Codex cursor on or off; off means your normal cursor. |
| Settings… | Size, colour, glow strength, animation speed, tilt/stretch amount, glide smoothing, motion trail, and whether to replace the link hand. Changes apply live. |
| Start with Windows | Adds or removes a `CodexCursor` entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, plus a `CodexCursor` sign-in task in Task Scheduler as a backup, because Explorer sometimes skips Run entries. Only one copy ever runs. |
| Exit | Restores your cursor and quits. |

Each standard Windows cursor gets a Codex-style version:

| Windows cursor | Shown as |
|---|---|
| Arrow | The Codex arrow. |
| Link hand | A Codex-style pointing hand, fingertip on the click point. It's optional in Settings; turned off, you get the Windows hand. |
| Busy, working in background | Codex's own "loading" state: the arrow sways ±10° at 0.73 Hz. |
| Text (I-beam) | A Codex-style I-beam with the same white edge, dark body and blue glow. |
| Resize (4 directions), move, crosshair | Codex-style double arrows, a four-way arrow and a plus. |

Shapes crossfade into each other. Codex itself only has the arrow, so the pointing hand, I-beam, resize, move and crosshair shapes are new designs in its style. The "unavailable", help and pen cursors, and apps' own custom cursors, stay native; the overlay hides while they show. Some system pop-ups are drawn in a window layer above anything an app can reach: taskbar previews, the Start menu, search, notifications, quick settings, Win+V clipboard history and the snipping bar. Over those, the app switches to real Windows cursors drawn with the same Codex artwork, so the look stays the same there but without the animations. On UAC prompts and the lock screen, Windows shows its own cursor.

![The real Windows cursors generated from the same artwork, with their click points in red](assets/hardware-cursors.png)

While you type, some apps (browsers, Electron apps) hide the cursor. Codex Cursor keeps showing it for up to 4 seconds after your last key press, then fades it out until you move the mouse.

## How your normal cursor is protected

The real cursor is never deleted. While the overlay is on, the standard cursors (arrow, hand, busy, text, resize, move, crosshair) are swapped for a transparent cursor with `SetSystemCursor`. They're restored with `SystemParametersInfo(SPI_SETCURSORS)`, which reloads your own cursor scheme from the registry. Restore happens in all of these cases:

- **Disable, Exit, Windows shutdown or sign-out:** restored immediately.
- **Crash:** unhandled-exception handlers restore the cursor before the process dies.
- **Killed from Task Manager, or a hard crash:** a tiny watchdog copy of the exe (`--watchdog`) sees the main process vanish and restores within about a second.
- **Both processes killed:** a marker file (`%LOCALAPPDATA%\CodexCursor\cursor-hidden.flag`) remains, and the next start restores first. Signing out and back in also resets the cursors, because `SetSystemCursor` changes don't survive a session.
- **Overlay stalls for over a second:** a real cursor (the Codex artwork) is shown until it recovers.

Manual restore is always available:

```powershell
& ".\dist\CodexCursor.exe" --restore
```

## Uninstall

1. Click **Exit** in the tray menu.
2. Run the following. It removes the start-up entry and sign-in task, restores the cursors and deletes `%LOCALAPPDATA%\CodexCursor` (settings and log):

```powershell
& ".\dist\CodexCursor.exe" --uninstall
```

3. Delete the `codex-cursor` folder.

## How faithful it is

Everything visual was recovered from the installed Codex app. Its overlay is `codex-computer-use-swift.exe`, a Swift program that draws through Windows.UI.Composition. Codex was read, never modified or launched. There are no image files: the cursor is vector data and constants compiled into that binary, and they're reproduced here exactly:

- The 9-element arrowhead path, drawn on a 126-unit canvas at 18 units, i.e. 18 px at 100% scaling. Curves are flattened to 32 steps and the fill uses 4×4 supersampling.
- A white 0.8-alpha stroke. Codex fills the body near-black at 0.16 alpha; here it's solid black.
- The accent "fog" glow, in the Codex default theme accent `#339CFF`. Codex stores it as solid out to radius 21, then a Gaussian falloff with sigma 12, peak alpha 0.5. Taken at face value, that halo is far bigger than what Codex shows on screen, so it's tightened here to hug the arrow: radius 7, sigma 5, peak 0.42.
- A blurred copy (radius 7) cross-faded in during fast motion.
- The click: Codex's pressed scale of 0.7. The arrow dips quickly, stays pressed for the whole click or drag, then springs back over Codex's 0.41 s settle time with a small overshoot. Codex's exact press curve couldn't be recovered, so this curve is tuned by feel.
- The "scoot" spring constants: stretch 0.38 and squash 0.18 along the travel axis, lean of up to 76°, and Codex's own response and damping pairs. Press scale is 0.7.

Two things are unavoidably different. Codex glides its cursor along a curved Bézier path between points it chooses itself; your real pointer must stay exactly under your hand, so here the cursor follows you and keeps Codex's deformation, press and blur animations. **Glide smoothing** in Settings adds Codex-like lag if you want it. **Glow strength** in Settings scales the halo further.

## Technical notes

- C# on .NET 8, pure Win32 interop. Each frame updates a small per-pixel-alpha layered window (`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST`) that follows the pointer across all monitors. It's click-through and never takes focus.
- Frames are paced by the compositor clock (`DCompositionWaitForCompositorClock`, falling back to `DwmFlush`), so the overlay runs at your display's refresh rate. Content is redrawn only while something animates.
- The app is per-monitor DPI v2 aware. Each monitor's scale is read under the pointer, and layers are cached per scale, so mixed-DPI setups switch without a hitch.
- Clicks come from a low-level mouse hook, with `GetAsyncKeyState` polling as a backup.
- Measured at 250% scaling on 4K: the worst-case frame (fast move + trail) renders in about 1.1 ms, and idle CPU is about 2–3% of one core.
- The overlay is a normal window, so it adds about one frame of latency compared with the hardware cursor.
- Diagnostics: set `CODEXCURSOR_STATS=1` before starting to log FPS and render times to `%LOCALAPPDATA%\CodexCursor\log.txt`. `--snapshot out.png [scale]` renders the animation states, and `--bench` times rendering.

## Project layout

| Path | Contents |
|---|---|
| `src/Program.cs` | Entry point, crash handlers and command-line modes. |
| `src/Interop/` | Win32 P/Invoke declarations. |
| `src/Safety/` | Hiding and restoring the system cursors, the watchdog process, logging. |
| `src/Rendering/` | The artwork (paths, glow, glyphs) and the overlay render loop with its animations. |
| `src/UI/` | Tray icon, emergency hotkey and the settings window. |
| `src/Config/` | Settings file and the start-with-Windows entry. |
| `assets/` | Preview images: every state on its own and combined (see [Assets](#assets)). |
| `scripts/` | Build script. |

## Assets

| Path | Contents |
|---|---|
| `assets/preview.png` | All overlay states in one image, on light and dark backgrounds. |
| `assets/states/*.png` | Each overlay state on its own, transparent, at 200 %: `rest`, `pressed`, `moving`, `moving-fast`, `loading`, `link-hand`, `text`, `resize-*`, `move`, `crosshair`, and the arrow-to-hand transition at 25/50/75 %. All share one canvas size with the click point in the same place, so they line up as frames. |
| `assets/hardware-cursors.png` | All real Windows cursors (used over system pop-ups) in one image, click points in red. |
| `assets/cursors/*.png` | Each of those cursors on its own, transparent, cropped to its glow. |

They're generated from the code with default settings. To regenerate them, from the project folder after building:

```powershell
& .\dist\CodexCursor.exe --export-assets .\assets 2
```

The last number is the scale (2 = 200 %).

## Build

```powershell
.\scripts\build.ps1
```

This needs the .NET 8 SDK. It publishes a single self-contained `dist\CodexCursor.exe`.
