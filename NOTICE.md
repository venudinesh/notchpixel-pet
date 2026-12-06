# NOTICE

## Frontend assets

The following files are the original Tamanotch frontend, extracted from the
shipped application and reproduced byte-identical:

```
wwwroot/index.html
wwwroot/settings.html
wwwroot/album.html
wwwroot/assets/*            (except the three files listed below)
wwwroot/sounds/*
wwwroot/icon.png
```

Copyright in those files belongs to their original author. This repository does
not license them and does not claim authorship. They are included so the
companion host can run the real UI rather than a lookalike. If you redistribute
this repository, that fact travels with it.

### Locally modified frontend files

Three files are the original assets with additions, not byte-identical copies:

```
wwwroot/assets/settings-BBs2rFPV.js    close button in the header, coin amount editor,
                                       "Refork by Mello.x" line
wwwroot/assets/main-6QRCV5QV.js        bubble union box published through set_hit_rects
wwwroot/assets/settings-B5LJkrW3.css   styles for the added controls
```

The additions are limited to: a close button that calls the existing
`hide_window` command, a number input plus Set button beside the coin display
that writes the wallet through the page's own store, a Quit row in the About
tab that calls `quit_app`, a bubble union box published through the existing
`set_hit_rects` path so the window region covers the speech bubble, and one
attribution line in the About tab.

One removal: the "Support Tamanotch / Buy me a coffee" row in the About tab and
its `buymeacoffee.com` URL constant are gone. That row was the original author's
tip jar and it does not belong in a refork. The `tamanotch.app` link above it is
untouched.

Nothing else in either file was changed.

## Reimplementation

Everything else is original:

```
src/*.cs
src/*.xaml
src/app.manifest
tools/make-icon.ps1
wwwroot/bridge.js
```

`src/app.ico` is generated from `wwwroot/icon.png` by `tools/make-icon.ps1`, so
it is the same artwork as the original icon, resampled. Same provenance as the
frontend above.

No code from the original Tauri host was decompiled into this repository. The
native side was written against the IPC contract observed in the shipped
bundle: command names, argument shapes, event names, payload shapes, store
schema, window modes and tray strings.
