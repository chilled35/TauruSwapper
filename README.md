# TauruSwapper

macOS-style virtual desktops for Windows, **one set per monitor**. Switching
desktops on one screen leaves the others alone, unlike Windows' own virtual
desktops, which switch every monitor at once.

## Features

- **4 desktops per monitor.** The tray icon shows each monitor's current desktop, left to right (e.g. `1/3/1`).
- **Four-finger swipe left/right** switches the desktop on the monitor under the pointer. The desktops
  follow your fingers and slide into place, or spring back if you don't swipe far enough.
- **Four-finger swipe up** opens an overview of that monitor's desktops: a picture of each one, the apps on it,
  click to go there, drag an app onto another desktop to move it.
- **Keyboard shortcuts** for everything (see below), changeable in `tauruswapper.cfg`.
- **Sets up Windows for you.** On first run it offers to set Windows' own four-finger swipes to
  "Nothing" (through the Settings app), so the two don't both react. Undo any time from the tray menu.
- **Safe.** Quitting brings every window back. If it's killed or crashes, the next start puts hidden windows
  back on their desktops (or shows them, if the monitors have changed).

## Running it

Needs the .NET 10 Desktop Runtime. There is no `.exe`; start the DLL with `dotnet`:

```powershell
Start-Process dotnet -ArgumentList '"<folder>\TauruSwapper.dll"' -WindowStyle Hidden
```

For a shortcut (e.g. in `shell:startup`), use the target
`"C:\Program Files\dotnet\dotnet.exe" "<folder>\TauruSwapper.dll"`. The console window it opens closes itself.

## Shortcuts

| Action | Default |
|---|---|
| Go to desktop 1–4 | Alt+Shift+1…4 |
| Send the active window to desktop 1–4 | Ctrl+Alt+Shift+1…4 |
| Previous / next desktop | Ctrl+Alt+Shift+Left / Right |
| Overview | Ctrl+Alt+Shift+Up |
| Turn shortcuts and swipes on/off | Ctrl+Alt+Shift+S |
| Quit (brings all windows back) | Ctrl+Alt+Shift+Q |

## Building

```powershell
dotnet publish TauruSwapper.csproj -c Release -o out
```

New to this, or would rather build it yourself than use a ready-made DLL? Follow the
step-by-step guide in [BUILDING.md](BUILDING.md).

The `out` folder is the whole app. `tauruswapper.cfg`, `tauruswapper.log` and `tauruswapper-hidden.txt`
are created next to the DLL on first run and hold each person's own settings and state.

## Credits

TauruSwapper's window management (one set of desktops per monitor, switched by hiding and showing
windows, and the `key=modifiers,vk` config format) is adapted from **virgo** by **Michael Henke**
(MIT licence), via a community fork that added per-monitor
desktops. The original C source is kept, unchanged, in [`third_party/virgo`](third_party/virgo).

TauruSwapper is a rewrite in C# for .NET. The touchpad gestures, sliding animation, overview,
Windows touchpad setup, layout recovery and logging are new.

## Licence

MIT. See [LICENSE](LICENSE), which includes the original virgo copyright notice.
