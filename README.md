# SpotiDial

> Previously **Spotify Volume Knob** — a lightweight, portable Windows system-tray utility that lets you hold a hotkey (default `Ctrl`) and turn your keyboard volume knob or scroll wheel to control **only Spotify's audio**, with 6 animated translucent glass overlay layouts running at 120 FPS.

## Highlights
- **Per-app Spotify volume control** via Core Audio (`ISimpleAudioVolume`) — never touches system volume or other apps.
- **Customizable keyboard & mouse combos** — hold `Ctrl` + knob/scroll/presets (`1–4`), plus mouse combos (e.g., Middle + Left/Right = Previous/Next, Middle + X1/X2 = Play/Pause) with a non-blocking FIFO replay queue.
- **6 distinct overlay layouts** (`Cover`, `Compact`, `Dial`, `Vinyl`, `EQ`, `Wave`) with live album art & dynamic cover color extraction via local Windows SMTC (zero web requests).
- **Taskbar-free tray flyout** with real-time translucent smoked glass that updates live while dragging.
- **120 FPS animations** powered by a high-resolution Windows waitable timer (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`) with 0% CPU when idle.
- **Stream & recording visible** — stays at `WDA_NONE` so Discord screen share, OBS Display Capture, and screenshots capture the overlay cleanly (only excludes itself transiently during backdrop captures).
- **Auto-updates via GitHub Releases** — checks on startup and every hour against GitHub Releases (with `version.json` fallback), verifies PE header/version/SHA-256, and swaps the executable atomically via a one-click sidebar button or tray menu item.
- **Low memory footprint** — transient DIB strip capture (no retained 27 MB LOH arrays) and automatic idle trimming (~1–2 MB active Working Set when idle).
- **Portable & zero dependencies** — pure C# compiled with the built-in .NET Framework 4.x `csc.exe`. Bilingual (`Deutsch` / `English`).

## Requirements
- Windows 10 / 11
- .NET Framework 4.x (preinstalled on Windows)
- To build: only PowerShell + built-in `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`

## Build
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
Produces:
- `SpotifyVolumeKnob.exe`
- `SpotifyVolumeKnob-Portable.zip` (`SpotifyVolumeKnob.exe` + `LIESMICH.txt`)

## Downloads & Releases
Prebuilt portable binaries (including archived older builds from `v2.2.0` onward) are published on the [Releases](../../releases) page.

## Workflow
See [CONTRIBUTING.md](CONTRIBUTING.md) for the branch, pull request, testing, and release workflow used for this repository.
