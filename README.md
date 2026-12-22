<div align="center">

<img src="docs/icon.png" width="120" alt="Music Widget icon"/>

# 🎵 Simple Music Widget

**A compact now-playing widget for Windows and Linux.**
Control apps and browsers through Windows SMTC or Linux MPRIS, or open local files directly in VLC or mpv.

**[Download Music Widget v1.7.1 for Windows x64][win-171]** · 75.52 MB · [Portable ZIP][zip-171] · Previous versions: [v1.7.0][win-170] · [v1.6.0][win-160] · [v1.5.0][win-150]

**[Download v1.7.1 for Ubuntu / Debian (.deb)](https://github.com/Wayan123/Simple-Music-Widget/releases/download/linux-v1.7.1/music-widget_1.7.1_all.deb)** · [Portable Linux archive](https://github.com/Wayan123/Simple-Music-Widget/releases/download/linux-v1.7.1/music-widget-1.7.1-linux.tar.gz) · [Linux setup](#linux)

<img src="docs/music-widget-youtube-demo.gif" width="800" alt="Music Widget 1.6.0 on Windows: search YouTube, play a result, adjust volume, view history and choose VLC or mpv"/>

</div>

The silent demo shows Music Widget 1.6.0 playing [Hiraeth by Scott Buckley](https://www.youtube.com/watch?v=XPZL2yFOeA8) on Windows. It uses a temporary profile and a live YouTube search. Network waits are shortened. The background and captions are part of the demo, not the widget.

Social-video sources, English captions, and music attribution: [`videos/music-widget-demo/`](videos/music-widget-demo/README.md).

---

## ✨ Why this widget?

Music Widget follows compatible media players using **SMTC** on Windows and **MPRIS** on Linux. Both versions support local files, YouTube search and direct VLC and mpv sessions. The features below describe the Windows version; see [Linux](#linux) for its desktop integration.

- **Native Windows widget** — WPF with a self-contained Windows x64 release.
- 🌐 **Bilingual UI** — English by default with a compact `ID/EN` toggle saved between sessions.
- 📰 **Auto-scrolling track text** — long titles and artist names scroll smoothly from right to left so the full text remains readable.
- 🎛️ **Universal control** — prev / play-pause / next + live progress bar for any source.
- **Playback time** appears below the Windows timeline: elapsed time on the left and total duration on the right. `--:--` means the source has not provided that time.
- **Seek** by clicking the timeline or dragging to preview a time and releasing. The elapsed time follows the preview without hiding the artist. With the timeline focused, Left and Right move five seconds. Paused tracks stay paused. Streams without a known duration and players that do not expose seeking remain read-only.
- **Volume and Boost** control only the built-in player, never system volume. Boost is off at startup. Enable it to raise the slider limit from 100% to 200%. A peak limiter reduces clipping; start low, especially with headphones.
- 📁 **Broad local media support** — play common audio/video containers (`mp3`, `mp4`, `mkv`, `webm`, `flac`, `ogg`, and more) by extracting audio when needed.
- 🔎 **YouTube search & play (audio only)** — no browser needed, with clean music-template previews and a hideable results/history list.
- 🕘 **History** — past searches autocomplete; played tracks are saved and replayable.
- ▶️ **Play all** — queue an entire result list or your history (auto-advances).
- 🔁 **Repeat & Loop** — replay the last track, or loop the current one forever.
- 🗑️ **One-tap delete** — remove any history item with its little ✕.
- 🚀 **Auto-start + optional auto-show**: runs at boot and appears when music plays, unless you explicitly Hide or Minimize it.
- 🙈 **Hide, Minimize, restore, and resize**: Hide/Minimize stays in the tray until an explicit summon. Resize horizontally with either edge grip; expand/restore preserves your previous width and dragged position.
- **Windows updates**: check for new releases, download in the background and install when you exit from the tray.

---

## 📸 Screenshots

| Windows 1.6.0 · Compact player | Volume |
|---|---|
| <img src="docs/compact-widget.png" width="400" alt="Compact YouTube playback with scrolling title"/> | <img src="docs/volume-preview.png" width="440" alt="Expanded player paused with the volume slider at 40 percent"/> |
| **YouTube search** | **Playback history** |
| <img src="docs/search.png" width="440" alt="Live YouTube results for Scott Buckley Hiraeth"/> | <img src="docs/history.png" width="400" alt="Played track available in History"/> |
| **Windows · Open with** | **Linux · GTK player** |
| <img src="docs/players.png" width="420" alt="Open files with the built-in player, VLC or mpv"/> | <img src="docs/linux-widget.png" width="410" alt="Linux Music Widget with playback controls"/> |

---

## Windows updates

If you use v1.6.0 or earlier, [install v1.7.1][win-171] once to enable automatic updates. Installed copies of v1.7.0 and later can update when a signed release appears on GitHub. To upgrade immediately, run the latest installer.

Open **Settings → Updates**. The widget checks GitHub at startup, every 12 hours while running and when you choose **Check for updates**.

- **Automatic** (default): download in the background and install when you select **Exit** from the tray. Hiding or minimizing the widget does not install anything.
- **Ask first**: download in the background, then wait for **Install and restart**.
- **Manual**: notify only. Choose **Download**, then **Install and restart**.

The widget checks a signed manifest and the ZIP size and SHA-256 before applying an update. It keeps settings and history outside the application folder, preserves the uninstaller and restores the previous files if the new window fails its startup check. Windows needs the system OpenSSH client with `ssh-keygen -Y verify`. Portable copies, developer builds and unsupported installations use the release page instead. If Drive returns a warning or quota page, the widget will not install it.

## Appearance and sound

The header shows the running build version. Open the gear button to choose Graphite, Light or Ocean, keep the window above others, or turn scrolling text off. Glass makes the background translucent without fading the controls. It needs a compositing desktop on Linux. Close settings with the gear or Esc to save. Reset restores appearance and sound defaults without clearing history.

Under **Background**, choose **Peaks**, **Sunset** or **Aurora**. **Auto · 5 min** cycles through these offline illustrations every five minutes while the widget is visible. Choose **Plain** to turn pictures off. Color themes and Glass work independently of the picture.

The built-in player has Bass, Mid and Treble controls (±6 dB) and Flat, Bass + and Vocals presets. Changes apply when you open the next track or press Replay. They do not interrupt the current track or affect external applications. Windows needs FFmpeg for non-flat EQ, including local MP3 and WAV files. Flat preserves normal playback.

On Windows, the status under the title distinguishes connecting to YouTube from preparing audio. **Replay** can reuse the last checked stream address for up to ten minutes. The address stays in memory, not in history. Only **Play all** prepares the next address while the current song plays. It checks availability without downloading the whole next track. Changing the queue or switching to local playback cancels that work.

---

## ▶️ Demo (how it works)

1. **Play music in an SMTC app** — for example, YouTube in Chrome or Edge. Available controls, artwork and timeline depend on what the player publishes. Players that only listen to global media keys, without publishing an SMTC session, cannot be detected.
2. **Open local media** — click the file button. Choose **Built-in player** for audio only, or **Open with VLC** / **Open with mpv** for one or more files. Install the chosen player first; its executable must be registered in Windows App Paths or on PATH.
3. **Search YouTube** — click 🔎, type a song, press Enter. Pick a result to play its audio right inside the widget (no browser).
4. **Adjust volume** using the speaker button. Enabling **Boost** does not raise the current volume. Disabling it caps the level at 100%. Volume changes apply to the playing audio without reopening the track. Seeking beyond the buffer can still require a short wait.
5. **Read long tracks** — hover to read the full title or artist. Long text scrolls unless Windows animations are disabled.
6. **Play all** — hit **▶ Play all** to queue the whole list; it auto-advances track to track.
7. **History**: use **List** to show/hide the list and switch with **Results** / **History**. Results retains the latest completed search independently of history and autocomplete suggestions.
8. **Repeat / Loop** — 🔁 replays the last track; the loop button repeats the current one endlessly.
9. **Hide / Unhide** — click ✕ to hide the widget and stop automatic popups while media keeps playing. Use the tray icon or launch shortcut again to Unhide.
10. **Minimize / Expand**: use `_` to hide to the tray until you summon the widget again. The expand button widens the widget; toggling it again restores the previous width.
11. **Switch language** — click the tiny `ID/EN` button to switch between English and Indonesian.
12. **Delete** — click the small ✕ on any history row to remove it.

**Direct playback:** Only a VLC or mpv window opened from the widget is controlled directly. Previous, play/pause, next and progress follow that player. Use its own volume and repeat controls. Hide and Minimize leave it running. Choose **Close external player**, switch playback source or exit the widget to close that session. Other player windows are not closed. VLC uses a temporary password-protected loopback HTTP endpoint; mpv uses a unique local named pipe. No permanent player configuration is required.

Drag the left or right edge grip to resize horizontally. A minimum width keeps window and playback controls reachable, and the current monitor's work area bounds the width. Focus a grip and use Left/Right arrows for keyboard resizing. Search and volume panels still determine the height automatically.

Local/YouTube playback owns the displayed title, source, and progress until it finishes or stops; unrelated SMTC events cannot replace that metadata.

---

## 🚀 Install (Windows)

**For normal users:** Windows 10/11. The release installer is self-contained and does not require a separate .NET install.

**For YouTube playback:** install `yt-dlp` and `ffmpeg` from trusted package managers:

```powershell
winget install yt-dlp.yt-dlp Gyan.FFmpeg
```

**For developers:** install the .NET 8 SDK:

```powershell
winget install Microsoft.DotNet.SDK.8
```

### Recommended: Windows installer `.exe`

Windows installers download from Google Drive. GitHub hosts the [release notes](https://github.com/Wayan123/Simple-Music-Widget/releases) and Linux packages, not the Windows installers.

| Windows x64 package | Size | SHA-256 |
|---|---:|---|
| [MusicWidgetSetup-1.7.1-win-x64.exe][win-171] | 75.52 MB | `022c9e393aa10e9d00bd7a3328e108098a11fadf4ed0de142305616d6acdbb9b` |
| [MusicWidget-portable-1.7.1-win-x64.zip][zip-171] | 76.80 MB | `78131a04731bd47a602c0edc53fa5677df3fb1233f813980a24b1d913b25c562` |
| [MusicWidgetSetup-1.7.0-win-x64.exe][win-170] | 75.43 MB | `d98bed2c82705a777df2e38d1e0d4c52198637aaffcc560a0f912ae43c16e6e3` |
| [MusicWidgetSetup-1.6.0-win-x64.exe][win-160] | 75.25 MB | `25f68119ef82fa526f941f5c2814c25b8fde79db3686cf0406cc326b7123a508` |
| [MusicWidgetSetup-1.5.0-win-x64.exe][win-150] | 75.22 MB | `e9c90a7a1cb86ce5064cce5c8d6747c9468c2703ea3de0c96812a625a99af84e` |

[win-171]: https://drive.usercontent.google.com/download?id=1ntH-DmKJJsQ9S4tx74kZtKdyZMA4rtT-&export=download&confirm=t
[zip-171]: https://drive.usercontent.google.com/download?id=1WOBtXOlAsTIDPwzxlcNla7CuzeCtuyfl&export=download&confirm=t
[win-170]: https://drive.usercontent.google.com/download?id=1EwfD0vxorxrO3D8Qj6SZsXxseFR43xwB&export=download&confirm=t
[win-160]: https://drive.usercontent.google.com/download?id=1Hptn5z1n-S0xT2pXDF8OyhOmnIziI0jU&export=download&confirm=t
[win-150]: https://drive.usercontent.google.com/download?id=107pF8593Yw2TPKaNXQNiBItn4YN_1B58&export=download&confirm=t

Release installers are self-contained for Windows x64, so users do not need to install the .NET Desktop Runtime separately. The installer is per-user (no admin required), adds a Start Menu shortcut, supports uninstall from Windows Settings, and can optionally add Desktop/Startup shortcuts when built with Inno Setup.

Google Drive may ask for confirmation. Before running the installer, check its hash in PowerShell. For an older version, use the matching filename from the table:

```powershell
Get-FileHash "$HOME\Downloads\MusicWidgetSetup-1.7.1-win-x64.exe" -Algorithm SHA256
```

Compare the result with the matching row above. If the hash differs, do not run the file. Otherwise, run the installer and open **Music Widget** from the Start Menu.

> Note: builds are currently unsigned until a code-signing certificate is available, so Windows SmartScreen may show a warning.

### Developer one-click setup

```powershell
git clone https://github.com/Wayan123/Simple-Music-Widget.git
cd Simple-Music-Widget
powershell -ExecutionPolicy Bypass -File install.ps1
```

`install.ps1` stops only the widget running from this checkout's `publish` folder, builds the app, adds **Startup** and **Start Menu** shortcuts, and launches it. Manage `yt-dlp` and `ffmpeg` separately.

### Build release artifacts

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -SelfContained
```

This publishes the app, copies `LICENSE`/`README.md` into the payload, creates a portable ZIP, builds an installer `.exe`, and writes a SHA256 checksum file. If Inno Setup is unavailable locally, the script falls back to a no-admin IExpress installer.

### Or just run

```powershell
dotnet run -c Release
```
### Regression checks (Windows)

```powershell
powershell -NoProfile -File scripts/regression-window-controls.ps1
```

The default suite exercises real WPF windows, native geometry, button hit targets, both resize grips, repeated minimize/restore, metadata precedence, stale search completions, and Results/History transitions. It does not run the normal startup path, contact YouTube, alter saved preferences/history, signal an existing widget instance, or stop other processes. CI runs this suite before the publish smoke test.

For an interactive Windows session with SMTC and media playback available:

```powershell
powershell -NoProfile -File scripts/regression-window-controls.ps1 -IncludePlayback
```

This requires `ffmpeg`. It plays synthetic silent audio, checks track identity and volume across source changes, and replaces a track while FFmpeg is buffering. It briefly publishes a test SMTC session. Use `-Suite Window` or `-Suite Presentation` to select the offline suites, and `-SnapshotDirectory <path>` for screenshots containing only fixture data.

### Opt-in live checks (Windows desktop)

Run `powershell -NoProfile -File scripts/regression-window-controls.ps1 -Suite YouTube` for a real search and muted playback of [Scott Buckley's Hiraeth](https://www.youtube.com/watch?v=XPZL2yFOeA8), pause/resume, replay and a switch to local audio. It reports the time from selection and replay to the first advancing playback position. This contacts YouTube using `yt-dlp` and FFmpeg.

Use `-Suite Chrome` or `-Suite Edge` to compare the progress bar with a real audio element playing a temporary silent file in a disposable browser profile. `-Suite VLC` and `-Suite mpv` launch the selected player with silent WAV and tagged FLAC fixtures. They exercise direct controls, title, artist, progress, source changes and player exit without SMTC discovery. Run one suite at a time with other playback idle. None is part of the default offline checks.

### Changes in v1.7.1

- Windows shows elapsed time and total duration below the timeline. Dragging previews the target time without replacing the artist.
- Windows and Linux add three optional backgrounds with automatic rotation. Existing profiles keep their plain background until you choose a picture.

### Changes in v1.7.0

- Windows adds selectable update modes, download progress and installation on tray exit. The update controls are available in English and Indonesian.
- Windows and Linux add a seekable timeline and optional volume boost for built-in playback.

### Changes in v1.6.0

- Windows checks a direct audio stream first. If that format is unavailable or the address is rejected, it falls back to standard extraction.
- Replay reuses recent stream addresses on Windows. Play all prepares one track ahead.
- Both desktops show the version and offer themes, glass, scrolling text controls and a three-band equalizer.

### Changes in v1.5.0

- Open files directly in VLC or mpv without relying on SMTC.
- Titles no longer wait for artwork. Local files use available music tags and fall back to the filename.
- Long titles and artist names scroll at a steady speed without clipping the end of the text.

- The progress bar uses the source duration rather than the length of a partially buffered MP3. A stream without a known duration does not display a false percentage.
- External playback follows SMTC position and speed changes without counting time spent paused when the player reuses its last timestamp.
- Editing a pending query cancels its search process. Suggestions appear as you type unless you explicitly hide the list.
- Only tracks opened by the player enter played history. Repeat also works with the last local file.
- Changing tracks during buffering cancels the old load. Skipping the final track returns control to external media.
- Alt+F4 exits the widget. Use Hide or Minimize to keep playback running in the tray.
- The fallback installer now includes the same runtime and language folders as the portable ZIP.

- Minimize-to-tray no longer mixes native minimized state with hidden state, and media events cannot undo explicit Hide/Minimize.
- Window actions use a full-width header; minimum width and bounded horizontal grips prevent clipped controls.
- Expand/restore retains custom width and position, including the opposite edge at the maximum resize limit.
- Owned playback metadata is updated directly after loading instead of depending on SMTC feedback.
- Results, History, suggestions, loading, and errors have separate state; tab/language changes no longer discard results or replace history with a late response.
- Source changes preserve volume because WPF `MediaPlayer.Close()` resets its native volume to 50%.

An already-running widget is not hot-reloaded by a build. Exit that instance through the tray's **Keluar** menu before launching `bin\Release\net8.0-windows10.0.19041.0\MusicWidget.exe`; launching another copy while it is running only summons the existing instance.


---

## 🧠 How it stays "one widget for all"

Browser and music-app controls use **SMTC** (`Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager`) when the app publishes a session. Direct VLC and mpv playback takes precedence until that player closes. For built-in YouTube playback, `yt-dlp` resolves the audio stream and `ffmpeg` buffers it locally. Windows uses Media Foundation and shared-mode WASAPI through NAudio for built-in playback.

> ⚠️ Playing YouTube audio outside a browser is against YouTube's ToS and can break when YouTube changes. Keep `yt-dlp` and `ffmpeg` updated through your package manager, for example `winget upgrade yt-dlp.yt-dlp Gyan.FFmpeg`.

---

## 🔒 Privacy and local data

Music Widget stores lightweight local preferences/history only on your machine:

- YouTube search history and played-track history: `%AppData%\\MusicWidget`
- Language preference: `%AppData%\\MusicWidget\\language.txt`
- Installed app files, when using the installer: `%LocalAppData%\\Programs\\MusicWidget`

The app does not upload history to any service. YouTube search/playback uses your locally installed `yt-dlp` executable.

---

## 🗂️ Project structure

| File | Role |
|------|------|
| `MediaService.cs` | SMTC wrapper: read active session, snapshot, prev/play/next |
| `DirectPlayer.cs`, `MpvPlayer.cs` | Direct VLC HTTP and mpv IPC sessions |
| `LocalPlayer.cs`, `LiveGain.cs` | Local and YouTube playback, volume, limiter, loop and queue events |
| `YouTubeService.cs` | yt-dlp search + audio-URL resolve; yt-dlp/ffmpeg path resolve |
| `HistoryStore.cs` | JSON persistence for searches & played tracks |
| `UpdateService.cs` | GitHub Releases version checker |
| `TrayIcon.cs` | System-tray icon (hide / unhide / exit) |
| `App.xaml.cs` | Single-instance entry point (summons running instance) |
| `MainWindow.xaml(.cs)` | UI overlay, search/history, queue, repeat/loop, auto show-hide |
| `install.ps1` | Developer publish + Startup/Start-Menu shortcuts |
| `scripts/build-installer.ps1` | Release artifact builder: portable ZIP + installer `.exe` |
| `scripts/regression-window-controls.ps1` | Isolated WPF/native window and presentation regression runner; optional real playback smoke |
| `tests/MusicWidget.Regression.csproj` | Windows regression executable with synthetic fixtures and no personal singleton interaction |
| `installer/MusicWidget.iss` | Inno Setup installer definition |
| `.github/workflows/ci.yml` | PR/main build and publish smoke test |
| `make_icon.py` | Generates the futuristic 3D icon |

---

## 📦 Releasing a new version (maintainer)

1. Bump `<Version>` in `MusicWidget.csproj`, run the regression suite and [build the Windows packages locally](#build-release-artifacts).
2. Upload the self-contained Windows EXE and portable ZIP to Google Drive as separate files. Give anyone with the link **Viewer** access. Keep each version at its own file IDs.
3. Download without signing in and compare the SHA-256 with the local `dist/` checksum. Update the download links, size, filename, hash and change notes in this README before merging to `main`.
4. Tag the verified `main` commit with the matching `vX.Y.Z` version. Run `python3 scripts/sign-windows-update.py DRIVE_ZIP_FILE_ID --key ~/.ssh/id_ed25519_github_signing.pub` with the release key loaded into your SSH agent. Attach **only** `dist/MusicWidget-win-x64.update.json` to the Windows release before publishing. Include the Drive EXE link, filename and SHA-256 in the notes. Never attach Windows binaries. The manifest is signed in the `music-widget-win-x64` namespace. If the signing key changes, existing clients will require a trusted manual upgrade.
5. Keep the Windows release marked **Latest** for the Windows updater. Publish Linux packages under `linux-vX.Y.Z` without marking them latest. Attach the `.deb`, `.tar.gz`, SHA-256 manifest and its SSH signature to that release, not to the source tree.

On WSL, keep the [original 1.7.0 Windows ZIP](https://drive.usercontent.google.com/download?id=1cOc8ztBKzR7c8pr3B1UlsP2G09WPFADV&export=download&confirm=t) in `dist/` as `MusicWidget-portable-1.7.0-win-x64.zip`. After building the new self-contained packages, run `sh scripts/test-windows-update.sh --live`. The test checks the old ZIP's SHA-256, runs the 1.7.0 updater against a locally signed candidate in an isolated folder and tests rollback. `--live` also checks the public GitHub feed. Neither step modifies the desktop installation.

---

## Linux

Music Widget 1.7.1 for Linux needs Python 3.10+, GTK 3, mpv and a desktop session with D-Bus. The packages use system libraries rather than bundling them.

On Ubuntu 22.04+ or Debian 12+, download the [Debian package](https://github.com/Wayan123/Simple-Music-Widget/releases/download/linux-v1.7.1/music-widget_1.7.1_all.deb) and [SHA-256 manifest](https://github.com/Wayan123/Simple-Music-Widget/releases/download/linux-v1.7.1/music-widget-1.7.1-linux-SHA256SUMS.txt) into the same folder. From that folder, run:

```sh
sha256sum --check --ignore-missing music-widget-1.7.1-linux-SHA256SUMS.txt &&
    sudo apt install ./music-widget_1.7.1_all.deb
```

Open **Music Widget** from the application menu or run `music-widget`. APT may download additional dependencies. The [Linux release](https://github.com/Wayan123/Simple-Music-Widget/releases/tag/linux-v1.7.1) also includes a portable archive and instructions for verifying the signed manifest.

To run directly from the repository instead:

```sh
sudo apt install python3-gi python3-gi-cairo gir1.2-gtk-3.0 mpv
/usr/bin/python3 linux/widget.py
```

- **External players:** the widget follows MPRIS players on your session bus, preferring a playing source. Position, duration and transport controls depend on the player.
- **Local playback:** use Open to select files. The built-in audio player runs mpv without a video window. Choose VLC or mpv to open a separate player with its own controls. VLC is optional and needs its HTTP interface (`vlc`, `vlc-data` on Ubuntu/Debian).
  On X11 systems without a working GPU context, start with `MUSIC_WIDGET_MPV_VO=x11 music-widget` to use mpv's software X11 output.
- **YouTube:** put an up-to-date `yt-dlp` and its supported JavaScript runtime on PATH. Open Search, enter a title and press Enter. Play a result or the entire list. Only successful YouTube plays enter History.
- **Window:** drag the header, resize from either side, or toggle width. Minimize uses the tray when supported, otherwise the taskbar. Launch again to restore. Close or Ctrl+Q exits and stops only playback launched by this widget. Your desktop may override always-on-top and positioning.
- **Preferences:** English/Indonesian, recent searches and YouTube history are saved in `$XDG_CONFIG_HOME/music-widget/state.json` (default `~/.config/music-widget/state.json`). Linux uses the desktop launcher rather than Windows startup and update notifications.

### Build Linux packages locally

```sh
sh linux/build.sh
sudo apt install ./dist/music-widget_1.7.1_all.deb
music-widget
```

Alternatively, extract `dist/music-widget-1.7.1-linux.tar.gz` and run `./music-widget-1.7.1/widget.py` with the same system dependencies. Keep generated packages in `dist/` until publishing them to GitHub Releases.

### Linux checks

`sh linux/test.sh` uses a private D-Bus session, Xvfb, `xauth`, FFmpeg, mpv, VLC and a temporary profile. Add `--youtube` to check a live search and muted playback. Add `--capture` to refresh the Linux screenshot in `docs/`.

---

## 📄 License

MIT — free to use, modify, and share.
