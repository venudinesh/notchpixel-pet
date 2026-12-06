# NotchPixel Pet — Tamanotch companion

**Refork by Mello.x**

A Windows desktop cat that lives at the top of your screen, driven by the real
Tamanotch frontend. The UI is the shipped `index.html` + `assets/*.js` bundle,
unmodified. The native shell around it is a WPF + WebView2 process that answers
the exact Tauri IPC contract the page expects.

```
dotnet build -c Release
dotnet run -c Release
```

---

## What this is

The original Tamanotch is a Tauri app: a Rust host plus a bundled web frontend.
This project keeps the frontend and replaces the Rust host with a WPF host that
implements the same command and event surface over WebView2.

Nothing in `wwwroot/` was rewritten. A single shim, `wwwroot/bridge.js`, installs
`window.__TAURI_INTERNALS__` and `window.__TAURI_EVENT_PLUGIN_INTERNALS__` before
the page boots, so the bundle talks to the native host through the same
`invoke` / `listen` API it was compiled against.

Verified against the shipped bundle: 27 commands, 8 events, 31 `island_call`
methods, 25 store keys.

---

## Requirements

Build:

- Windows 10 1809+ or Windows 11, x64
- .NET SDK 10.0
- WebView2 Runtime (present on Windows 11, and on any machine with Edge)

Run a published build:

- .NET Desktop Runtime 10.0
- WebView2 Runtime

---

## Install

Per-user, no admin, no MSI. From the repo:

```powershell
.\install.ps1
```

From the release zip: unzip it, then run the `install.ps1` sitting next to the
`NotchPixel.Pet` folder.

```powershell
.\install.ps1 -NoLaunch -NoDesktopShortcut -NoAutostart
```

It copies the app to `%LOCALAPPDATA%\Programs\NotchPixel.Pet`, writes a Start
Menu shortcut, registers `NotchPixel Pet` in Settings > Apps, and adds the
autostart value `HKCU\...\Run\Cutti` — the same value name the original
Tamanotch used, so a machine that had it installed keeps one cat, not two.

Remove it with `.\uninstall.ps1`, Settings > Apps, or
`uninstall.ps1 -KeepData` to keep coins, pet state and the album
(`%LOCALAPPDATA%\NotchPixel\Pet`).

---

## Build and run

```powershell
git clone <repo>
cd notchpixel-pet
dotnet build -c Release
dotnet run -c Release
```

Publish a folder you can copy anywhere:

```powershell
.\build.ps1                 # framework-dependent, ~27 MB
.\build.ps1 -SelfContained  # bundles the .NET runtime, ~150 MB
```

Output lands in `dist\NotchPixel.Pet\`.
`wwwroot\` must sit next to `NotchPixel.Pet.exe`; the build copies it for you.

Single-file publish is not used, because `wwwroot` is loaded from disk as loose
files by design — the frontend stays readable and editable after install.

---

## Using it

| Action | Result |
| --- | --- |
| Click the island at the top of the screen | Opens the room UI |
| Drag the island | Repositions the window |
| Click the cat | Heart / purr reaction |
| Drag the cat | Picks it up; release drops it with momentum |
| Gear icon in the room | Settings |
| Close button in the settings header | Hides the settings window (island keeps running) |
| Coin row in Settings → Desktop or Shop | Type an amount, press Enter or Set |
| Settings → About → Quit | Stops the island and the pet |
| Album button | Photo album window |
| Tray icon → menu | Open, let him out, next round, break, album, pause music, settings |
| Tray icon → double click | Toggle the room |

The cat roams the screen when let out, perches on window edges, sleeps on a
schedule, and persists hunger / happiness / energy / health between runs.

---

## Where data lives

```
%LOCALAPPDATA%\NotchPixel\Pet\store.json      pet state, album, settings
%LOCALAPPDATA%\NotchPixel\Pet\pet.log         diagnostic trace
%USERPROFILE%\Pictures\Tamanotch\             saved album photos
HKCU\Software\Microsoft\Windows\CurrentVersion\Run   value "Cutti" (autostart)
```

These paths are deliberately separate from a real Tamanotch install, so both can
coexist on one machine.

---

## Architecture

```
src/
  App.xaml(.cs)      startup, single-instance mutex, trace listener
  PetWindow.xaml     the window; WebView2CompositionControl host
  PetWindow.xaml.cs  hit testing, placement, resize, window modes
  Bridge.cs          the 27 commands, event emit, island_call forwarding
  Bus.cs             native -> page event broadcast
  Windows.cs         cached secondary windows (settings, album)
  AuxWindow.cs       opaque secondary window host
  Tray.cs            Shell_NotifyIcon tray icon + popup menu
  Screens.cs         monitor enumeration and placement
  Desktop.cs         window scan, foreground window, perches
  Media.cs           WinRT SMTC media detection
  Store.cs           JSON store with patch / wipe semantics
  WebEnv.cs          one shared WebView2 environment, stale-cache sweep
  app.ico            window and tray icon
  app.manifest       per-monitor-v2, DPI aware
tools/
  make-icon.ps1      regenerates src\app.ico from wwwroot\icon.png
wwwroot/
  bridge.js          the Tauri shim (only added file)
  index.html         island + room
  settings.html      settings surface
  album.html         album surface
  assets/            shipped JS/CSS bundle
  sounds/            shipped WAVs
  icon.png
```

### The three load-bearing decisions

**1. Composition control, not `WebView2`.**

`Microsoft.Web.WebView2.Wpf.WebView2` derives from `HwndHost`. It creates a real
child HWND, and the desktop composites that child as an opaque surface — every
transparent pixel in the page paints black, no matter what
`DefaultBackgroundColor` says. The window uses `WebView2CompositionControl`,
which visual-hosts the same content through DirectComposition inside the WPF
visual tree. Page alpha reaches the window surface, DWM composites the desktop
through it, and there is no child HWND to fight.

**2. Hit testing: a window region on the host *and* on WebView2's input window.**

The page publishes live interactive rectangles through `set_hit_rects` on every
animation frame. `PetWindow.UpdateWindowRegion()` turns them into a union of
`CreateRectRgn` rectangles — the island and the cat, each with its own padding —
and installs it with `SetWindowRgn`. Outside that region the window manager
never hit-tests this process, so the desktop below owns those pixels outright.

Three flags are not enough, and each one fails for its own reason:

- `WS_EX_TRANSPARENT` is a paint-ordering flag. The click still targets the
  window.
- `HTTRANSPARENT` from `WM_NCHITTEST` is only honoured while the hit test stays
  inside the owning thread. The desktop runs in `explorer.exe`.
- A region on the WPF host does not clip WebView2. WebView2 hosts its input in a
  **separate top-level window** (class `Chrome_WidgetWin_1`, titled after the
  host) owned by the `msedgewebview2` process, and that window is what
  `WindowFromPoint` returns. The same region is therefore mirrored onto every
  such window, translated by the offset between the two windows' screen origins,
  and re-resolved on a slow cadence because WebView2 recreates it.

The region is cleared (`SetWindowRgn(hwnd, IntPtr.Zero, true)`) on the host and
on each WebView2 window whenever the pet is not roaming, so strip and panel mode
keep a normal rectangular window.

The screen-sized drag sentinel the page publishes while the cat is carried is
honoured only while `VK_LBUTTON` is down. A release that lands off-window never
clears it, and a full-screen region would swallow the desktop for good.

`HitsAny` inflates each published rect by a few DIPs for the style toggle, which
stays as a second layer for the frame between two region updates.
`WS_EX_NOACTIVATE` and `WS_EX_TOOLWINDOW` keep the window out of focus and out
of Alt+Tab, so a roaming cat never steals keystrokes.

**3. The page owns the logic.**

`island_call` is a forwarder, not an implementation. When native code needs to
act on the pet — tray menu, media change, screen change — it emits an event or
forwards a method and lets the bundle's own state machine decide. There is no
duplicated cat logic on the native side.

### Window modes

| Mode | Size |
| --- | --- |
| `strip` | 184 × 24 DIP, centred at the top |
| `panel` | 720 × 320 DIP, centred at the top (default) |
| `full` | whole work area, needed when the cat roams |

Sizes are device-independent pixels; the process is per-monitor-v2 aware, so on
a 125% display they are multiplied by 1.25 at the device level.

---

## IPC contract

Commands (page → native):

```
boot                load_store          store_patch         store_wipe
set_window_mode     set_hit_rects       reposition          hide_window
quit_app            idle_seconds        show_settings       show_album
open_url            set_autostart       autostart_enabled   list_screens
set_screen          set_tray_state      keyboard_note       island_call
log_error           album_save_photo    album_photo         logs
desktop_info        desktop_scan        publish_status
```

Events (native → page):

```
cursor {x, y, drag}         tray (string)       window-shown
island-status (stream)      island-call {method, args}
screen-changed              store-patch {entries, wiped}     media {playing, track}
```

`bridge.js` is the only file that knows any of this. The bundle calls
`window.__TAURI_INTERNALS__.invoke(cmd, args)` and receives a promise; the shim
posts to `chrome.webview` and resolves on the reply.

---

## Troubleshooting

**A black rectangle behind the island.** The composition control was replaced by
plain `WebView2`. Put `WebView2CompositionControl` back in `PetWindow.xaml`.

**Clicks do nothing but the cat animates.** `set_hit_rects` is not arriving, so
the window is fully click-through. Check `pet.log` for `set_hit_rects` entries;
the page publishes them continuously while the island animates.

**The desktop becomes unclickable while the cat roams.** The region is not
installed, or it is installed on the host but not on WebView2's input window.
Both must hold:

- `UpdateWindowRegion()` ran with `_roam` true, so `_hitRects` is non-empty.
- `FindWebViewWindows()` found the `Chrome_WidgetWin_1` window titled after the
  pet. If it did not, WebView2 had not created it yet; the 30-tick resync in
  `Pump()` catches it a second later.

Confirm with `tools\probe-style.ps1 -RegionProbe` (region type and box on the
host) and by calling `WindowFromPoint` on an empty desktop coordinate — it must
return the desktop `SysListView32`, not `Chrome_RenderWidgetHostHWND`.

**The cat stops following the pointer.** That is intended. `boot` returns
`cursorPoll: true`, which turns off the page's own `followPageCursor()` path and
leaves the host `cursor` event as the only source. The bundle's own gates keep
following rare: distance under 300 px, cursor moved within 1.2 s, 90 s since the
last follow, plan weight 1, pounce cooldown 25 s.

Verify with `tools\probe-click.ps1` (real click delivery at a coordinate while
the cat is out).

**Window is invisible but the process runs.** `wwwroot` is missing beside the
exe. The app shows a message box and exits with code 2 in that case.

**Second launch exits immediately.** Single instance. A mutex named
`Local\NotchPixel.Pet` is held by the first process.

**`dotnet build` cannot find `src\App.xaml`.** You are on an SDK older than 10.
The project targets `net10.0-windows10.0.19041.0`.

**Log lines are truncated around 220 characters.** By design — `set_hit_rects`
payloads would otherwise fill the file. Use DevTools for full payloads.

**An edited frontend asset does not show up after a rebuild.** WebView2 keeps
`Cache`, `Code Cache`, `GPUCache` and `Service Worker` in
`%LOCALAPPDATA%\NotchPixel\Pet\EBWebView` and serves the virtual host from them.
`WebEnv.DropStaleCache` deletes those four directories whenever the exe is newer
than `build.stamp` in the output folder, so a normal rebuild is enough. If you
changed a file without rebuilding the exe, delete those folders by hand.

**The tray shows the generic Windows icon.** `app.ico` is missing or the exe was
built without `ApplicationIcon`. Run `tools\make-icon.ps1` and rebuild.

---

## Provenance

`wwwroot/assets`, `wwwroot/sounds`, `wwwroot/icon.png`, `index.html`,
`settings.html` and `album.html` are the original Tamanotch frontend, recovered
from the shipped application and reproduced byte-identical. They are not
original work of this repository, and no license is granted over them here.

Two settings assets carry local additions (a close button, a coin amount editor,
a Quit row). `NOTICE.md` lists them and describes exactly what was added.
`src/app.ico` is derived from the original `wwwroot/icon.png` and inherits the
same provenance.

Everything in `src/`, `tools/` and `wwwroot/bridge.js` is the reimplementation.

---

## Refork

**Refork by Mello.x** — the Windows host, the region work, the installer and the
release packaging are a refork of the Tamanotch frontend onto a WPF + WebView2
shell. The frontend inside `wwwroot/` remains the original work it was built
from.
