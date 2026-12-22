<div align="center">
  <img src="docs/logo.png" width="112" alt="Audial Logo" />
  <h1>Audial</h1>
  <p>Dedicated Spotify volume control, live desktop overlays, and Fullscreen Studio for Windows.</p>
  <p>
    <a href="https://github.com/SplxtSmly/Audial/releases/latest"><strong>Download Latest Release</strong></a>
    &nbsp;|&nbsp;
    <a href="#previews">Previews</a>
    &nbsp;|&nbsp;
    <a href="#features">Features</a>
    &nbsp;|&nbsp;
    <a href="#shortcuts">Shortcuts</a>
    &nbsp;|&nbsp;
    <a href="#build-from-source">Build</a>
  </p>
</div>

---

## Highlights

- **Per-App Spotify Volume Control** (keyboard knob or mouse scroll, without touching system volume)
- **8 Live Desktop Overlays** (Vinyl, Audio-Reactive Wave, Cover, Compact, Dial, EQ, Split-Flap, Hi-Fi)
- **Fullscreen Studio Mode** (Cover, Vinyl & Ambient stages with blurred artwork backdrops)
- **4 Built-In Switchable Fonts** (Space Grotesk, Doto, Oxanium, Unbounded)
- **Dynamic Album Cover Color Sync** (live overlay, UI & system tray icon tinting)
- **Interactive & Click-Through Modes** (drag-to-seek, drag volume, Shuffle, Smart Shuffle, Repeat, Like)
- **Stream & Recording Visible** (shows up cleanly in OBS and Discord streams)
- **Single Portable `.exe`** (no installer, zero dependencies, built-in GitHub auto-updater)

---

## Previews

### Overlays (Vinyl & Audio-Reactive Wave)
<p align="center">
  <img src="docs/preview-overlays.png" alt="Audial Vinyl and Wave Overlays" width="100%" />
</p>

### Fullscreen Studio
<p align="center">
  <img src="docs/preview-fullscreen.png" alt="Audial Fullscreen Studio" width="100%" />
</p>

### Settings Interface
<p align="center">
  <img src="docs/preview-settings.png" alt="Audial Settings UI" width="92%" />
</p>

### 4 Switchable Fonts
<p align="center">
  <img src="docs/preview-fonts.png" alt="Audial Built-In Fonts" width="100%" />
</p>

---

## Features

### Audio & Controls
- **Isolated Spotify Volume**: Adjusts only Spotify's Windows Core Audio session while keeping games, Discord, and system audio untouched.
- **Smooth Volume Transitions**: Eased volume ramps when jumping between presets or scrolling fast, with configurable step size.
- **Auto-Pause at 0%**: Optional setting that pauses Spotify when volume hits 0% and resumes playback when turned back up.
- **Live Two-Way Spotify Sync**: Toggle Play/Pause, Next/Previous, Shuffle, Smart Shuffle, Repeat, and Liked Songs directly from the overlay or Fullscreen Studio without stealing window focus.

### Overlays & Personalization
- **8 Layouts**: Cover, Compact, Dial, Vinyl (with animated skip swap & tonearm), Audio-Reactive EQ, Audio-Reactive Wave, Split-Flap Display, and Hi-Fi Receiver.
- **Background Modes**: Live blurred Glass, accent-tinted Glass, or completely Transparent with adjustable opacity.
- **Always-On & Click-Through**: Keep the overlay pinned on screen with optional full click-through or interactive controls-only mode.
- **Dynamic Branding**: Choose any accent color or sync automatically to the current song's album cover. The system tray icon updates live to match.
- **4 Embedded Fonts**: Switch instantly between Space Grotesk, Doto, Oxanium, and Unbounded in `Settings > Style`.
- **Scrolling Track Titles**: Long song names scroll smoothly instead of cutting off.

### Fullscreen Studio
- **3 Visual Stages**: Cover hero, spinning Vinyl record, and Ambient waveform stage.
- **3 Artwork Backdrops**: Full Album Artwork, subtly Spinning Cover, or Atmospheric Blur with adjustable intensity.
- **Responsive Layout**: Automatically adapts to both widescreen (16:9 / ultrawide) and portrait (9:16) monitors.
- **Quick Settings**: Right-click the overlay or press `F11` (configurable) to jump in and switch stages or backdrops on the fly.

### Lightweight & Portable
- **Zero External Dependencies**: Pure C# (.NET Framework 4.x), single portable executable with shared global config in `%AppData%\SpotiDial\settings.ini`.
- **Built-In Auto-Updater**: Checks GitHub Releases on startup and hourly, verifies SHA-256 checksums, and displays a built-in What's New & Changelog tab.
- **Languages**: English and German (`EN` / `DE`).

---

## Shortcuts

All shortcuts can be customized in `Settings > Shortcuts`.

| Shortcut | Action |
| :--- | :--- |
| `Ctrl` + Volume Knob / Scroll | Spotify volume up / down |
| `Ctrl` + Volume Knob Press | Play / Pause |
| `Ctrl` + `Left` / `Right` | Previous / Next track |
| `Ctrl` + `1` / `2` / `3` / `4` | Jump to 25% / 50% / 75% / 100% (or custom presets) |
| `Middle Mouse` + `Left` / `Right` | Previous / Next track |
| `Middle Mouse` + Side Buttons | Play / Pause |
| `F11` | Toggle Fullscreen Studio |

---

## Download & Usage

1. Download `SpotifyVolumeKnob.exe` (or `SpotifyVolumeKnob-Portable.zip`) from the [Latest Release](https://github.com/SplxtSmly/Audial/releases/latest).
2. Run the `.exe` anywhere. Audial starts directly in your Windows system tray.
3. Left-click or right-click the tray icon to open Settings or quick actions.

> **Note:** Because the binary is not code-signed, Windows SmartScreen may show a prompt on first launch. Click **More info** -> **Run anyway**.

### Requirements
- Windows 10 or Windows 11 (64-bit)
- Spotify Desktop app

---

## Build from Source

No Visual Studio or NuGet packages required. Uses the built-in Windows `.NET Framework 4.x` C# compiler:

```powershell
.\build.ps1
```

This compiles `SpotifyVolumeKnob.exe` (with embedded fonts and multi-resolution icon) and packages `SpotifyVolumeKnob-Portable.zip`.
